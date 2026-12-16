namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 回声抑制策略 ①：播放时间窗抑制（D-17）。系统混音采集到「自己刚播出去的译文」时，
/// 该段的采集结束时刻必然落在对应播放区间附近，因此按时间窗直接丢弃。
/// 保护带吸收输出设备缓冲、采集缓冲与段尾静音检测带来的偏移；
/// 只按文本之外的时间信息判定，不消耗额外算力，是两条策略中最先命中、成本最低的一条。
/// </summary>
public sealed class PlaybackWindowEchoSuppressor : IEchoSuppressor
{
    /// <summary>窗口起点前推量：吸收播放登记与采集时间戳的先后抖动（默认 100ms）。</summary>
    public static readonly TimeSpan DefaultLeadGuard = TimeSpan.FromMilliseconds(100);

    /// <summary>窗口终点后延量：覆盖设备缓冲、回声拖尾与段尾判定延迟（默认 500ms）。</summary>
    public static readonly TimeSpan DefaultTailGuard = TimeSpan.FromMilliseconds(500);

    /// <summary>保留的播放记录条数上限，超出后丢弃最旧记录（默认 32 段）。</summary>
    public const int DefaultCapacity = 32;

    private readonly object _gate = new();
    private readonly Queue<PlaybackRecord> _records = new();
    private readonly TimeSpan _leadGuard;
    private readonly TimeSpan _tailGuard;
    private readonly int _capacity;

    /// <param name="leadGuard">窗口起点前推量，默认 <see cref="DefaultLeadGuard"/>。</param>
    /// <param name="tailGuard">窗口终点后延量，默认 <see cref="DefaultTailGuard"/>。</param>
    /// <param name="capacity">保留的播放记录条数，默认 <see cref="DefaultCapacity"/>。</param>
    public PlaybackWindowEchoSuppressor(TimeSpan? leadGuard = null, TimeSpan? tailGuard = null, int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "播放记录容量必须为正数。");
        }

        _leadGuard = leadGuard ?? DefaultLeadGuard;
        _tailGuard = tailGuard ?? DefaultTailGuard;
        _capacity = capacity;
    }

    /// <inheritdoc />
    public void RegisterPlayback(PlaybackRecord playback)
    {
        lock (_gate)
        {
            while (_records.Count >= _capacity)
            {
                _records.Dequeue();
            }

            _records.Enqueue(playback);
        }
    }

    /// <inheritdoc />
    public EchoDecision Evaluate(string sourceText, TimeSpan capturedAt)
    {
        lock (_gate)
        {
            foreach (var record in _records)
            {
                if (capturedAt >= record.StartAt - _leadGuard && capturedAt <= record.EndAt + _tailGuard)
                {
                    return EchoDecision.Suppressed(EchoSuppressionStrategy.PlaybackWindow);
                }
            }
        }

        return EchoDecision.Accept;
    }
}
