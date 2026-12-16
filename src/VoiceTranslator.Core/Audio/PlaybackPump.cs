using System.Diagnostics;

namespace VoiceTranslator.Core.Audio;

/// <summary>
/// 播放输出端：Core 只交出统一的 16kHz / 单声道 / 16bit PCM，真实设备写入与格式转换在 Desktop（D-09、NFR-05）。
/// 抽出接口是为了让播放线程在没有音频设备的环境里也能测试（NFR-09）。
/// </summary>
public interface IPlaybackSink
{
    /// <summary>把一帧统一格式 PCM 送入输出设备；实现方负责转成设备混音格式。</summary>
    void Write(ReadOnlySpan<byte> pcm);
}

/// <summary>
/// 播放线程（docs/音频链路设计.md §5）：按 20ms 帧从 <see cref="PlaybackQueue"/> 取音频写设备，
/// 段首帧/段末帧回调给调度器（SL 终点与 <c>Completed</c>），队列空时不写设备以免设备一直“有声”。
/// 节奏由单调时钟控制：每次唤醒把已写音频补到「已流逝时间 + 设备缓冲」为止，
/// 吸收定时器抖动，避免按固定节拍写不满设备缓冲而欠载。
/// 只依赖队列与 <see cref="IPlaybackSink"/>，不引用任何 Pipeline 类型。
/// </summary>
public sealed class PlaybackPump
{
    /// <summary>唤醒周期（默认 20ms，与帧长一致）。</summary>
    public const int DefaultTickMilliseconds = 20;

    /// <summary>允许领先真实时间的音频量，取设备的共享模式缓冲（默认 100ms）。</summary>
    public static readonly TimeSpan DefaultDeviceBuffer = TimeSpan.FromMilliseconds(100);

    private readonly PlaybackQueue _queue;
    private readonly IPlaybackSink _sink;
    private readonly Action<string>? _onSegmentFirstFrame;
    private readonly Action<string>? _onSegmentEnd;
    private readonly TimeSpan _deviceBuffer;
    private readonly int _tickMilliseconds;
    private readonly TimeSpan _frameDuration;

    private long _framesWritten;

    /// <param name="queue">段级播放队列，唯一消费方。</param>
    /// <param name="sink">输出设备写入端。</param>
    /// <param name="onSegmentFirstFrame">某段首帧写入设备后回调（打 SL 终点、登记播放起点）。</param>
    /// <param name="onSegmentEnd">某段末帧写入设备后回调（推进 <c>Completed</c>）。</param>
    /// <param name="deviceBuffer">允许领先真实时间的音频量，默认 <see cref="DefaultDeviceBuffer"/>。</param>
    /// <param name="tickMilliseconds">唤醒周期，默认 <see cref="DefaultTickMilliseconds"/>。</param>
    public PlaybackPump(
        PlaybackQueue queue,
        IPlaybackSink sink,
        Action<string>? onSegmentFirstFrame = null,
        Action<string>? onSegmentEnd = null,
        TimeSpan? deviceBuffer = null,
        int tickMilliseconds = DefaultTickMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(sink);
        if (tickMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tickMilliseconds), tickMilliseconds, "唤醒周期必须为正。");
        }

        _deviceBuffer = deviceBuffer ?? DefaultDeviceBuffer;
        if (_deviceBuffer < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(deviceBuffer), deviceBuffer, "设备缓冲不能为负。");
        }

        _queue = queue;
        _sink = sink;
        _onSegmentFirstFrame = onSegmentFirstFrame;
        _onSegmentEnd = onSegmentEnd;
        _tickMilliseconds = tickMilliseconds;
        _frameDuration = TimeSpan.FromSeconds(queue.FrameBytes / (double)PcmFormat.Speech16kMono.BytesPerSecond);
    }

    /// <summary>已写入设备的帧数（含欠载补的静音帧），供日志与取证使用。</summary>
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    /// <summary>
    /// 播放循环：直到 <paramref name="cancellationToken"/> 取消。取消是正常停止路径，不抛给调用方。
    /// 每取到一帧就立即写设备；欠载静音帧（<see cref="PlaybackFrame.IsUnderrun"/>）只写不通知。
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var frame = new byte[_queue.FrameBytes];
        var clock = Stopwatch.StartNew();
        var written = TimeSpan.Zero;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tickMilliseconds));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                while (true)
                {
                    if (!_queue.TryReadFrame(frame, out var info))
                    {
                        // 队列已空：把“已写音频”基准拉回当前时刻，避免长时间空闲后一次性补播。
                        written = clock.Elapsed;
                        break;
                    }

                    _sink.Write(frame);
                    written += _frameDuration;
                    Interlocked.Increment(ref _framesWritten);

                    if (!info.IsUnderrun)
                    {
                        if (info.IsSegmentFirst)
                        {
                            _onSegmentFirstFrame?.Invoke(info.SegmentId);
                        }

                        if (info.IsSegmentEnd)
                        {
                            _onSegmentEnd?.Invoke(info.SegmentId);
                        }
                    }

                    if (written - clock.Elapsed >= _deviceBuffer)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 会话停止（FR-501）：正常退出，不向上抛。
        }
    }
}
