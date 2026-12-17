namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 有上限的字幕滚动历史（FR-505）：只保留最近 N 行，避免长时间会话无限占用内存。
/// 空白行不入库，便于调用方直接用 <see cref="SubtitleFormatter"/> 的结果判断。
/// </summary>
public sealed class SubtitleHistory
{
    public const int DefaultCapacity = 200;

    private readonly Queue<string> _lines;

    public SubtitleHistory(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "字幕历史容量必须大于 0。");
        }

        Capacity = capacity;
        _lines = new Queue<string>(capacity);
    }

    public int Capacity { get; }

    public int Count => _lines.Count;

    /// <summary>按时间顺序的字幕行快照。</summary>
    public IReadOnlyList<string> Lines => _lines.ToArray();

    public void Add(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        while (_lines.Count >= Capacity)
        {
            _lines.Dequeue();
        }

        _lines.Enqueue(line);
    }

    public void Clear() => _lines.Clear();
}
