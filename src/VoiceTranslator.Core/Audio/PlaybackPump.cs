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
/// 输出设备侧的固定延迟（设备缓冲 + 传输）：写入的第 1 帧要再过这么久才真正可听。
/// 播放泵用它把「写入时刻」换算成「可听时刻」，回声抑制的时间窗按可听区间判定（D-17）。
/// 未实现该接口的 sink 视为 0（测试替身与丢弃式 sink）。
/// </summary>
public interface IAudioOutputLatency
{
    TimeSpan OutputLatency { get; }
}

/// <summary>
/// 播放线程（docs/音频链路设计.md §5）：按 20ms 帧从 <see cref="PlaybackQueue"/> 取音频写设备，
/// 段首帧/段末帧回调给调度器（SL 终点与 <c>Completed</c>），队列空时不写设备以免设备一直“有声”。
/// 节奏由单调时钟控制：每次唤醒把已写音频补到「已流逝时间 + 设备缓冲」为止，
/// 吸收定时器抖动，避免按固定节拍写不满设备缓冲而欠载。
///
/// 回调同时给出**预计可听时刻**（同一单调时钟）：从设备缓冲被填满的第一帧起按音频偏移累加，
/// 再加上 <see cref="IAudioOutputLatency.OutputLatency"/>。回声抑制用它登记播放区间，
/// 而不是用出队/写入时刻——后者会比真实出声提前一个设备缓冲与设备延迟。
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
    private readonly Action<string, TimeSpan>? _onSegmentFirstFrame;
    private readonly Action<string, TimeSpan>? _onSegmentEnd;
    private readonly TimeSpan _deviceBuffer;
    private readonly int _tickMilliseconds;
    private readonly TimeSpan _frameDuration;
    private readonly Func<TimeSpan> _clock;
    private readonly TimeSpan _outputLatency;

    private long _framesWritten;

    /// <param name="queue">段级播放队列，唯一消费方。</param>
    /// <param name="sink">输出设备写入端；实现了 <see cref="IAudioOutputLatency"/> 时其延迟计入可听时刻。</param>
    /// <param name="onSegmentFirstFrame">某段首帧写入设备后回调：段 id 与该帧的预计可听时刻（打 SL 终点、登记播放起点）。</param>
    /// <param name="onSegmentEnd">某段末帧写入设备后回调：段 id 与该帧**播完**的预计可听时刻（推进 <c>Completed</c>、登记播放终点）。</param>
    /// <param name="deviceBuffer">允许领先真实时间的音频量，默认 <see cref="DefaultDeviceBuffer"/>。</param>
    /// <param name="tickMilliseconds">唤醒周期，默认 <see cref="DefaultTickMilliseconds"/>。</param>
    /// <param name="clock">会话单调时钟；默认从构造时开始计时。可听时刻与调用方打点必须用同一时钟。</param>
    /// <param name="outputLatency">显式指定输出延迟；为 null 时取 sink 的 <see cref="IAudioOutputLatency"/>，都没有则为 0。</param>
    public PlaybackPump(
        PlaybackQueue queue,
        IPlaybackSink sink,
        Action<string, TimeSpan>? onSegmentFirstFrame = null,
        Action<string, TimeSpan>? onSegmentEnd = null,
        TimeSpan? deviceBuffer = null,
        int tickMilliseconds = DefaultTickMilliseconds,
        Func<TimeSpan>? clock = null,
        TimeSpan? outputLatency = null)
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

        _outputLatency = outputLatency ?? (sink as IAudioOutputLatency)?.OutputLatency ?? TimeSpan.Zero;
        if (_outputLatency < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLatency), outputLatency, "输出延迟不能为负。");
        }

        _queue = queue;
        _sink = sink;
        _onSegmentFirstFrame = onSegmentFirstFrame;
        _onSegmentEnd = onSegmentEnd;
        _tickMilliseconds = tickMilliseconds;
        _frameDuration = TimeSpan.FromSeconds(queue.FrameBytes / (double)PcmFormat.Speech16kMono.BytesPerSecond);

        if (clock is null)
        {
            var stopwatch = Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }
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
        var written = _clock();
        var audibleBase = (TimeSpan?)null;
        var audioOffset = TimeSpan.Zero;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tickMilliseconds));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                while (true)
                {
                    if (!_queue.TryReadFrame(frame, out var info))
                    {
                        // 队列已空：把“已写音频”基准拉回当前时刻，避免长时间空闲后一次性补播；
                        // 同时结束本轮连续播放，下一段从新的可听基准开始计时。
                        written = _clock();
                        audibleBase = null;
                        audioOffset = TimeSpan.Zero;
                        break;
                    }

                    // 本轮连续播放的起点：设备缓冲开始被填满的时刻 + 设备侧固定延迟。
                    audibleBase ??= _clock() + _outputLatency;
                    var audibleStart = audibleBase.Value + audioOffset;

                    _sink.Write(frame);
                    written += _frameDuration;
                    audioOffset += _frameDuration;
                    Interlocked.Increment(ref _framesWritten);

                    if (!info.IsUnderrun)
                    {
                        if (info.IsSegmentFirst)
                        {
                            _onSegmentFirstFrame?.Invoke(info.SegmentId, audibleStart);
                        }

                        if (info.IsSegmentEnd)
                        {
                            // 末帧的终点取帧尾：该帧播完时这段音频才真正结束。
                            _onSegmentEnd?.Invoke(info.SegmentId, audibleStart + _frameDuration);
                        }
                    }

                    if (written - _clock() >= _deviceBuffer)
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
