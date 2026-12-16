namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 切句 → 识别的有界段通道（docs/翻译流水线设计.md §4.1：容量 4 段，满时丢最旧未处理段并计数）。
/// 采集侧投递段不等待任何阶段完成（NFR-07）；通道满时不阻塞采集，只挤掉最旧的一段，
/// 由调用方把被挤出的段标为 <see cref="SegmentDropReason.ChannelBacklog"/>（段只在被挤出后计入丢弃）。
/// 纯内存结构、无 I/O，便于单测（NFR-09）；线程安全：采集线程写、管线线程读。
/// </summary>
public sealed class SegmentChannel
{
    /// <summary>默认容量：4 段（docs/翻译流水线设计.md §4.1）。</summary>
    public const int DefaultCapacity = 4;

    private readonly object _sync = new();
    private readonly Queue<Entry> _entries = new();
    private readonly int _capacity;

    private long _dropped;

    public SegmentChannel(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "段通道容量必须大于 0。");
        }

        _capacity = capacity;
    }

    public int Capacity => _capacity;

    /// <summary>通道内尚未被识别侧取走的段数。</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>因通道满被挤出的段数累计（会话级计数，NFR-11）。</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// 投递一段：立即返回，不阻塞采集（NFR-07）。通道已满时挤掉最旧的一段并返回它，
    /// 调用方须把它标为 <see cref="SegmentDropReason.ChannelBacklog"/>。
    /// 段音频会被复制，调用方可以立即复用原缓冲。
    /// </summary>
    /// <returns>被挤出的最旧段；通道未满时为 null。</returns>
    public Segment? Write(Segment segment, ReadOnlyMemory<byte> pcm)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (pcm.IsEmpty)
        {
            throw new ArgumentException("段音频不能为空。", nameof(pcm));
        }

        Segment? evicted = null;
        lock (_sync)
        {
            if (_entries.Count >= _capacity)
            {
                evicted = _entries.Dequeue().Segment;
                Interlocked.Increment(ref _dropped);
            }

            _entries.Enqueue(new Entry(segment, pcm.ToArray()));
        }

        return evicted;
    }

    /// <summary>识别侧取一段：按投递顺序 FIFO，通道为空返回 false。</summary>
    public bool TryRead(out Segment? segment, out ReadOnlyMemory<byte> pcm)
    {
        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                segment = null;
                pcm = ReadOnlyMemory<byte>.Empty;
                return false;
            }

            var entry = _entries.Dequeue();
            segment = entry.Segment;
            pcm = entry.Pcm;
            return true;
        }
    }

    private sealed record Entry(Segment Segment, byte[] Pcm);
}
