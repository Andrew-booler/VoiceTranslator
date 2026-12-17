using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

public sealed class SessionRecordFormatterTests
{
    private static readonly SessionRecordMetadata Metadata = new(
        new DateTimeOffset(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(8)),
        "系统混音（WASAPI Loopback）",
        "zh",
        "扬声器 (Realtek(R) Audio)");

    private static SegmentSummary Segment(
        string id,
        string? source,
        string? translated,
        SegmentState state = SegmentState.Completed,
        SegmentDropReason? drop = null,
        double latencyMs = 850) =>
        new(
            id,
            state,
            source,
            translated,
            drop,
            drop is null ? null : "detail",
            drop is null ? TimeSpan.FromMilliseconds(latencyMs) : null,
            TimeSpan.FromSeconds(1.25),
            TimeSpan.FromSeconds(2.5));

    [Fact]
    public void Tsv_Contains_Header_Metadata_And_Columns()
    {
        var tsv = SessionRecordFormatter.ToTsv(Metadata, Array.Empty<SegmentSummary>());

        Assert.Contains("# VoiceTranslator 会话记录", tsv, StringComparison.Ordinal);
        Assert.Contains("2026-12-17 10:30:00 +08:00", tsv, StringComparison.Ordinal);
        Assert.Contains("扬声器 (Realtek(R) Audio)", tsv, StringComparison.Ordinal);
        Assert.Contains(SessionRecordFormatter.Columns, tsv, StringComparison.Ordinal);
    }

    [Fact]
    public void Tsv_One_Row_Per_Segment_With_Timestamps_And_Sl()
    {
        var tsv = SessionRecordFormatter.ToTsv(Metadata, new[]
        {
            Segment("s-000001", "你好", "Hello"),
            Segment("s-000002", "回声", null, SegmentState.Dropped, SegmentDropReason.EchoSuppressed),
        });

        var rows = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .ToArray();

        Assert.Equal(3, rows.Length); // 列名 + 2 段
        Assert.Contains("Hello", rows[1], StringComparison.Ordinal);
        Assert.Contains("1.250\t2.500", rows[1], StringComparison.Ordinal);
        Assert.Contains("\tCompleted\t\t你好\tHello\t850", rows[1], StringComparison.Ordinal);
        Assert.Contains("\tDropped\tEchoSuppressed\t回声\t\t", rows[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Tabs_And_Newlines_Are_Replaced_To_Keep_Columns_Stable()
    {
        var tsv = SessionRecordFormatter.ToTsv(Metadata, new[]
        {
            Segment("s-1", "第一行\n第二行\t结尾", "line1\r\nline2"),
        });

        var row = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        Assert.Contains("第一行 第二行 结尾", row, StringComparison.Ordinal);
        Assert.Contains("line1  line2", row, StringComparison.Ordinal);
        Assert.Equal(8, row.Split('\t').Length);
    }

    [Fact]
    public void Null_Text_Is_Written_As_Empty_Column()
    {
        var tsv = SessionRecordFormatter.ToTsv(Metadata, new[]
        {
            Segment("s-1", null, null, SegmentState.Dropped, SegmentDropReason.EmptyText),
        });

        var row = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        Assert.Equal(8, row.Split('\t').Length);
        Assert.Contains("\tDropped\tEmptyText\t\t\t", row, StringComparison.Ordinal);
    }
}
