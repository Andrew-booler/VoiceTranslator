using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Pipeline;

/// <summary>会话停止时 VAD 收尾的结果（Q-14）。</summary>
/// <param name="OpenSegment">收尾前仍开口的那一段的语音时长（不含段尾静音）；没有开口段为 <see cref="TimeSpan.Zero"/>。</param>
/// <param name="EmittedSegments">本次 Flush 写入通道的段数；0 表示开口段短于最短有效时长、不足成段。</param>
public readonly record struct FeedFlush(TimeSpan OpenSegment, int EmittedSegments);

/// <summary>
/// 采集侧装配（docs/翻译流水线设计.md §4.1、docs/音频链路设计.md §3～§4）：
/// 环形缓冲 → 20ms 定长帧 → VAD 切句 → 有界段通道。全程流式：每次只从环形缓冲取一帧（640 字节），
/// 不整段加载音频，也不在采集线程上等待任何阶段（NFR-07）。
///
/// 线程约定：采集线程只调用 <see cref="Pump"/>，识别侧只调用 <see cref="TryTake"/>；
/// 两者之间由 <see cref="SegmentChannel"/> 的有界队列解耦，满时挤掉最旧未处理段并由本类标
/// <see cref="SegmentDropReason.ChannelBacklog"/>（段只在此处计入通道丢弃）。
/// 时间基准与会话单调时钟同源：段的 <see cref="Segment.PcmStart"/> / <see cref="Segment.PcmEnd"/>
/// 以构造时刻为原点，因此必须与调度器共用同一个会话时钟（<c>SegmentScheduler</c> 的 <c>clock</c>）。
/// 纯内存结构、无 I/O，可在无音频设备的环境下单元测试（NFR-09）。
/// </summary>
public sealed class CaptureSegmentFeed
{
    /// <summary>切句帧长：20ms = 320 样本 = 640 字节（docs/音频链路设计.md §2）。</summary>
    public const int FrameBytes = 640;

    /// <summary>保留最近被挤出的段数：仅用于日志与取证，不随会话无限增长。</summary>
    private const int RecentEvictedCapacity = 8;

    private readonly PcmRingBuffer _buffer;
    private readonly VoiceActivitySegmenter _segmenter;
    private readonly SegmentChannel _channel;
    private readonly Func<TimeSpan> _clock;
    private readonly Language _language;
    private readonly string _idPrefix;
    private readonly Action<ReadOnlyMemory<byte>>? _frameSink;
    private readonly byte[] _frame = new byte[FrameBytes];
    private readonly Queue<Segment> _recentEvicted = new();

    private long _sequence;
    private long _framesPumped;
    private long _segmentsIngested;
    private long _evicted;

    /// <param name="buffer">统一格式（16kHz / 单声道 / 16bit）的采集环形缓冲。</param>
    /// <param name="options">切句参数，默认 <see cref="VadOptions.Default"/>。</param>
    /// <param name="clock">会话单调时钟；为 null 时从构造时刻自行计时。段的时间戳以此刻为原点。</param>
    /// <param name="sourceLanguage">段的源语言，默认英文（英→中，2026-12-18 修订的默认方向）。</param>
    /// <param name="channelCapacity">段通道容量，默认 4 段（§4.1）。</param>
    /// <param name="segmentIdPrefix">段 id 前缀，默认 <c>s</c>。</param>
    /// <param name="frameSink">
    /// 提前送翻模式的帧消费者：提供后 <see cref="Pump"/> 只把整帧交给它，不再跑本地 VAD 切段
    /// （断句口径统一到服务端，见 docs/翻译流水线设计.md「提前送翻」）。为 null 时走原有 VAD 切段路径。
    /// </param>
    public CaptureSegmentFeed(
        PcmRingBuffer buffer,
        VadOptions? options = null,
        Func<TimeSpan>? clock = null,
        Language sourceLanguage = Language.En,
        int channelCapacity = SegmentChannel.DefaultCapacity,
        string segmentIdPrefix = "s",
        Action<ReadOnlyMemory<byte>>? frameSink = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        _buffer = buffer;
        _channel = new SegmentChannel(channelCapacity);
        _language = sourceLanguage;
        _idPrefix = segmentIdPrefix;
        _frameSink = frameSink;

        if (clock is null)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }

        // 构造时刻即采集流的时间原点：调用方应在采集启动后立刻构造，让 PcmStart/PcmEnd 与调度器时钟同源。
        _segmenter = new VoiceActivitySegmenter(options, _clock());
    }

    /// <summary>段通道容量（段）。</summary>
    public int ChannelCapacity => _channel.Capacity;

    /// <summary>段通道中尚未被识别侧取走的段数。</summary>
    public int ChannelPending => _channel.Count;

    /// <summary>因通道满被挤出的段数累计（会话级计数，NFR-11）。</summary>
    public long EvictedSegments => Interlocked.Read(ref _evicted);

    /// <summary>已从环形缓冲取出的 20ms 帧数。</summary>
    public long FramesPumped => Interlocked.Read(ref _framesPumped);

    /// <summary>已由 VAD 切出并写入通道的段数（含随后被挤出的段）。</summary>
    public long SegmentsIngested => Interlocked.Read(ref _segmentsIngested);

    /// <summary>切句阶段的会话级计数（帧数、产出段、过短丢弃、强制切分、静音门限）。</summary>
    public VoiceActivityStats VadStats => _segmenter.Stats;

    /// <summary>当前是否处于静音门限态（FR-207）。</summary>
    public bool SilenceGateActive => _segmenter.SilenceGateActive;

    /// <summary>最近被通道挤出的段（最多 8 段），供日志与取证打印丢弃原因。</summary>
    public IReadOnlyList<Segment> RecentEvicted
    {
        get
        {
            lock (_recentEvicted)
            {
                return _recentEvicted.ToArray();
            }
        }
    }

    /// <summary>
    /// 从环形缓冲取走当前可用的全部整帧并送入 VAD，把本次新切出的段写入通道。
    /// 不阻塞、不做 I/O；返回本次**切出的段数**（含因通道满被挤出的段）。
    /// 提前送翻模式（构造时给了 frameSink）下改为把整帧交给帧消费者、不切段，返回 0。
    /// </summary>
    public int Pump()
    {
        if (_frameSink is not null)
        {
            var fed = 0;
            while (_buffer.AvailableBytes >= FrameBytes)
            {
                var read = _buffer.Read(_frame);
                if (read <= 0)
                {
                    break;
                }

                _frameSink(_frame.AsMemory(0, read));
                fed++;
            }

            Interlocked.Add(ref _framesPumped, fed);
            return 0;
        }

        var frames = 0;
        while (_buffer.AvailableBytes >= FrameBytes)
        {
            var read = _buffer.Read(_frame);
            if (read <= 0)
            {
                break;
            }

            _segmenter.Push(_frame.AsSpan(0, read));
            frames++;
        }

        Interlocked.Add(ref _framesPumped, frames);

        return EmitReady();
    }

    /// <summary>
    /// 会话停止时的收尾（Q-14）：把 VAD 里仍在开口的那一段按已采集到的内容 Flush 成段并写入通道，
    /// 让「说完最后一句立刻点停止」不再必然丢句。返回收尾前开口段的语音时长与本次补出的段数。
    /// 通道满时仍按 <see cref="SegmentDropReason.ChannelBacklog"/> 挤出最旧段，计数口径与 <see cref="Pump"/> 一致。
    /// </summary>
    public FeedFlush Flush()
    {
        var openSegment = _segmenter.Flush();
        var emitted = EmitReady();
        return new FeedFlush(openSegment, emitted);
    }

    /// <summary>把 VAD 已经切出的段写入通道，返回本次写入的段数（含因通道满被挤出的段）。</summary>
    private int EmitReady()
    {
        var emitted = 0;
        while (_segmenter.TryTakeSegment(out var speech))
        {
            emitted++;
            Interlocked.Increment(ref _segmentsIngested);
            var segment = new Segment(
                $"{_idPrefix}-{Interlocked.Increment(ref _sequence):D6}",
                _language,
                speech.PcmStart,
                speech.PcmEnd);

            var evicted = _channel.Write(segment, speech.Audio);
            if (evicted is null)
            {
                continue;
            }

            // 通道满：最旧未处理段在此终态，不做识别、不产生阶段打点、不计入 SL（§4.2）。
            Interlocked.Increment(ref _evicted);
            evicted.Drop(
                SegmentDropReason.ChannelBacklog,
                _clock(),
                $"段通道已满（容量 {_channel.Capacity} 段，docs/翻译流水线设计.md §4.1）：挤掉最旧未处理段，不进入识别（FR-404）。");

            lock (_recentEvicted)
            {
                _recentEvicted.Enqueue(evicted);
                while (_recentEvicted.Count > RecentEvictedCapacity)
                {
                    _recentEvicted.Dequeue();
                }
            }
        }

        return emitted;
    }

    /// <summary>识别侧按投递顺序取一段；通道为空时返回 false。</summary>
    public bool TryTake(out Segment? segment, out ReadOnlyMemory<byte> pcm) => _channel.TryRead(out segment, out pcm);
}
