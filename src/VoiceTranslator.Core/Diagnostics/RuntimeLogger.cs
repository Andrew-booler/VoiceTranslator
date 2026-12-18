using System.Threading.Channels;

namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 异步日志写入器：调用方只做一次有界队列的 <c>TryWrite</c>，磁盘 I/O 全在独立写线程完成。
/// 队列满时 Trace/Debug 直接丢弃并计数（下一条记录前补一条丢弃汇总），Warn/Error 改为直写，
/// 保证「失败与异常必须优先留存」不被背压吞掉（FR-701、NFR-07）。
/// </summary>
public sealed class RuntimeLogger : IDisposable
{
    /// <summary>单条消息长度上限，避免异常文本或长字幕撑爆单行与文件预算。</summary>
    public const int MaxMessageLength = 4000;

    /// <summary>异常文本（含堆栈）长度上限。</summary>
    public const int MaxExceptionLength = 16000;

    private readonly RuntimeLogOptions _options;
    private readonly IRuntimeLogSink _sink;
    private readonly Channel<RuntimeLogEntry> _channel;
    private readonly LogRedactor _redactor;
    private readonly Task _writerTask;
    private readonly object _directSync = new();

    private long _dropped;
    private int _disposed;

    public RuntimeLogger(RuntimeLogOptions options, IRuntimeLogSink sink)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);

        _options = options;
        _sink = sink;
        _redactor = new LogRedactor(options.Secrets);
        _channel = Channel.CreateBounded<RuntimeLogEntry>(new BoundedChannelOptions(Math.Max(1, options.QueueCapacity))
        {
            // Wait 模式下 TryWrite 在队列满时立即返回 false（不阻塞），调用方据此计数或直写错误；
            // DropWrite 会让 TryWrite 仍返回 true，无法区分「已入队」与「被丢弃」。
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    /// <summary>该级别是否会被写入；调用方据此避免在热路径构造昂贵字符串。</summary>
    public bool IsEnabled(LogLevel level) => level >= _options.MinimumLevel && Volatile.Read(ref _disposed) == 0;

    /// <summary>因队列满被丢弃的低级别记录数（会话结束前可读）。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public void Write(LogLevel level, LogArea area, string message, Exception? exception = null)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var entry = CreateEntry(level, area, message, exception);
        if (_channel.Writer.TryWrite(entry))
        {
            return;
        }

        if (level >= LogLevel.Warn)
        {
            // 错误不走队列：低频、必须留住；直写只阻塞当前这一条记录。
            lock (_directSync)
            {
                WriteSink(entry);
            }

            return;
        }

        Interlocked.Increment(ref _dropped);
    }

    private RuntimeLogEntry CreateEntry(LogLevel level, LogArea area, string message, Exception? exception)
        => new(
            _options.Clock(),
            level,
            area,
            _redactor.Redact(Truncate(message, MaxMessageLength)),
            exception is null ? null : _redactor.Redact(Truncate(exception.ToString(), MaxExceptionLength)));

    private async Task WriteLoopAsync()
    {
        await foreach (var entry in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
            {
                WriteSink(new RuntimeLogEntry(
                    _options.Clock(),
                    LogLevel.Warn,
                    LogArea.Logging,
                    $"日志队列已满，丢弃 {dropped} 条低级别记录；Warn/Error 不受影响。"));
            }

            WriteSink(entry);
        }
    }

    /// <summary>写盘失败不能让应用崩溃，也不能让写线程退出：吞掉异常，后续记录继续尝试。</summary>
    private void WriteSink(RuntimeLogEntry entry)
    {
        try
        {
            _sink.Write(entry);
        }
        catch (Exception)
        {
            // 磁盘满、权限变化等：放弃这一条，不向调用方传播（日志不得影响会话）。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(_options.ShutdownTimeout);
        }
        catch (Exception)
        {
            // 超时或写线程异常：直接进入释放，不让退出被日志拖住。
        }
        finally
        {
            try
            {
                _sink.Dispose();
            }
            catch (Exception)
            {
                // 释放失败无补救动作。
            }
        }
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…（已截断）";
    }
}
