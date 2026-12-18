namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 进程级日志入口。未初始化（debug 模式关闭）时所有写入都是无副作用的空操作，
/// 因此采集、切句与播放代码里可以直接调用，不必到处判空。
/// 初始化与关闭只在宿主（Desktop 的 Program）执行一次；密钥脱敏在 <see cref="RuntimeLogger"/> 内完成。
/// </summary>
public static class RuntimeLog
{
    private static RuntimeLogger? _current;

    /// <summary>实际生效的日志目录；未启用时为 null。</summary>
    public static string? LogDirectory { get; private set; }

    /// <summary>主日志文件路径；未启用时为 null。</summary>
    public static string? MainLogFilePath { get; private set; }

    public static bool IsEnabled(LogLevel level) => Volatile.Read(ref _current)?.IsEnabled(level) ?? false;

    /// <summary>启用日志。重复调用会先关闭旧实例（主要供测试与诊断入口使用）。</summary>
    public static void Initialize(RuntimeLogOptions options, IRuntimeLogSink? sink = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var logger = new RuntimeLogger(options, sink ?? new RollingFileLogSink(options));
        LogDirectory = options.Directory;
        MainLogFilePath = Path.Combine(options.Directory, RuntimeLogOptions.MainFileName);
        Interlocked.Exchange(ref _current, logger)?.Dispose();
    }

    /// <summary>把队列里剩余记录落盘；未启用时无操作。</summary>
    public static void Shutdown() => Interlocked.Exchange(ref _current, null)?.Dispose();

    public static void Debug(LogArea area, string message) => Write(LogLevel.Debug, area, message);

    public static void Info(LogArea area, string message) => Write(LogLevel.Info, area, message);

    public static void Warn(LogArea area, string message, Exception? exception = null) =>
        Write(LogLevel.Warn, area, message, exception);

    public static void Error(LogArea area, string message, Exception? exception = null) =>
        Write(LogLevel.Error, area, message, exception);

    public static void Write(LogLevel level, LogArea area, string message, Exception? exception = null)
        => Volatile.Read(ref _current)?.Write(level, area, message, exception);
}
