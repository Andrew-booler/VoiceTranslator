using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 有上限的字幕滚动历史（FR-505）：只保留最近 N 行，避免长时间会话无限占用内存。
///
/// 行序必须与段的时间顺序一致：并发翻译时后段可能先完成，若按完成顺序追加，
/// 历史行就会颠倒（用户实测：u-000004 先于 u-000003 完成 → 字幕先显示后一句）。
/// 因此这里按段提交顺序（与调度器 <c>Segments</c>、会话记录 TSV 同源）占位：
/// 前段既没有字幕也未到终态时，后段先压住；前段到终态仍无字幕（失败/丢弃）则跳过，不阻塞。
/// 代价是后段字幕最多延后「前段翻译完成」的时间，换取历史行顺序稳定。
/// </summary>
public sealed class SubtitleHistory
{
    public const int DefaultCapacity = 200;

    private readonly SortedDictionary<int, string> _lines = new();

    /// <summary>下一个待装配的段序（段列表只追加，序号稳定）。</summary>
    private int _nextOrder;

    public SubtitleHistory(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "字幕历史容量必须大于 0。");
        }

        Capacity = capacity;
    }

    public int Capacity { get; }

    public int Count => _lines.Count;

    /// <summary>按段序的字幕行快照。</summary>
    public IReadOnlyList<string> Lines => _lines.Values.ToArray();

    /// <summary>
    /// 按段提交顺序装配新字幕：从 <see cref="_nextOrder"/> 起逐段推进，
    /// 遇到「尚无字幕且未到终态」的段就停下，等它定下来再显示后续段。
    /// 模式关闭时直接返回，不推进序号（重新打开后仍按原有语义补齐）。
    /// </summary>
    /// <returns>是否有新增行。</returns>
    public bool Append(IReadOnlyList<SegmentSummary> segments, SubtitleMode mode)
    {
        ArgumentNullException.ThrowIfNull(segments);

        if (mode == SubtitleMode.Off)
        {
            return false;
        }

        var added = false;
        while (_nextOrder < segments.Count)
        {
            var segment = segments[_nextOrder];
            var line = SubtitleFormatter.Format(segment, mode);

            if (line.Length > 0)
            {
                AddCore(_nextOrder, line);
                added = true;
                _nextOrder++;
                continue;
            }

            if (!Segment.IsTerminal(segment.State))
            {
                // 前段还在识别/翻译/合成：后段先不显示，避免历史行颠倒。
                break;
            }

            // 终态但没有字幕（识别/翻译失败、积压丢弃等）：留空跳过，不阻塞后面的段。
            _nextOrder++;
        }

        return added;
    }

    public void Clear()
    {
        _lines.Clear();
        _nextOrder = 0;
    }

    private void AddCore(int order, string line)
    {
        _lines[order] = line;

        // 超出上限时丢最旧（段序最小）的行。
        while (_lines.Count > Capacity)
        {
            _lines.Remove(_lines.Keys.First());
        }
    }
}
