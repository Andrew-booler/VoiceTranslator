using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

public sealed class SubtitleFormatterTests
{
    private static SegmentSummary Segment(string? source, string? translated, SegmentState state = SegmentState.Completed) =>
        new("seg-1", state, source, translated, null, null, null, TimeSpan.Zero, TimeSpan.FromSeconds(2));

    [Fact]
    public void Off_Produces_No_Line()
    {
        Assert.Equal(string.Empty, SubtitleFormatter.Format(Segment("你好", "Hello"), SubtitleMode.Off));
    }

    [Fact]
    public void Translation_Only_Uses_Translated_Text()
    {
        Assert.Equal("Hello", SubtitleFormatter.Format(Segment("你好", "Hello"), SubtitleMode.TranslationOnly));
    }

    [Fact]
    public void Translation_Only_Hides_Source_Without_Translation()
    {
        Assert.Equal(
            string.Empty,
            SubtitleFormatter.Format(Segment("你好", null, SegmentState.Recognized), SubtitleMode.TranslationOnly));
    }

    [Fact]
    public void Bilingual_Joins_Source_And_Translation()
    {
        Assert.Equal("你好\nHello", SubtitleFormatter.Format(Segment("你好", "Hello"), SubtitleMode.Bilingual));
    }

    [Fact]
    public void Bilingual_Falls_Back_To_Available_Text()
    {
        Assert.Equal(
            "你好",
            SubtitleFormatter.Format(Segment("你好", null, SegmentState.Recognized), SubtitleMode.Bilingual));
        Assert.Equal("Hello", SubtitleFormatter.Format(Segment(null, "Hello"), SubtitleMode.Bilingual));
    }

    [Fact]
    public void Blank_Text_Is_Treated_As_Missing()
    {
        Assert.Equal(string.Empty, SubtitleFormatter.Format(Segment("   ", null), SubtitleMode.Bilingual));
    }
}

public sealed class SubtitleHistoryTests
{
    private static SegmentSummary Segment(
        string id,
        SegmentState state,
        string? translated,
        double startSeconds = 0) =>
        new(
            id,
            state,
            SourceText: null,
            TranslatedText: translated,
            DropReason: null,
            DropDetail: null,
            Latency: null,
            PcmStart: TimeSpan.FromSeconds(startSeconds),
            PcmEnd: TimeSpan.FromSeconds(startSeconds + 1));

    [Fact]
    public void Later_Segments_Wait_For_Unfinished_Earlier_Segment()
    {
        // 复现用户实测：u-000004 先于 u-000003 完成。后段不能先进入历史，
        // 必须等前段定下来后按段序一起显示。
        var history = new SubtitleHistory();
        var segments = new List<SegmentSummary>
        {
            Segment("u-000003", SegmentState.Translating, null, 1),
            Segment("u-000004", SegmentState.Completed, "后一句", 2),
        };

        Assert.False(history.Append(segments, SubtitleMode.TranslationOnly));
        Assert.Empty(history.Lines);

        segments[0] = Segment("u-000003", SegmentState.Completed, "前一句", 1);
        Assert.True(history.Append(segments, SubtitleMode.TranslationOnly));
        Assert.Equal(new[] { "前一句", "后一句" }, history.Lines);
    }

    [Fact]
    public void Completed_Later_Segments_Are_Inserted_In_Segment_Order()
    {
        var history = new SubtitleHistory();
        var segments = new List<SegmentSummary>
        {
            Segment("u-000003", SegmentState.Translating, null, 1),
            Segment("u-000004", SegmentState.Completed, "二", 2),
            Segment("u-000005", SegmentState.Completed, "三", 3),
        };

        Assert.False(history.Append(segments, SubtitleMode.TranslationOnly));

        segments[0] = Segment("u-000003", SegmentState.Completed, "一", 1);
        Assert.True(history.Append(segments, SubtitleMode.TranslationOnly));
        Assert.Equal(new[] { "一", "二", "三" }, history.Lines);
    }

    [Fact]
    public void Terminal_Segment_Without_Subtitle_Does_Not_Block_Later_Lines()
    {
        var history = new SubtitleHistory();

        Assert.True(history.Append(
            new[]
            {
                Segment("u-000001", SegmentState.Dropped, null, 0),
                Segment("u-000002", SegmentState.Completed, "后一句", 1),
            },
            SubtitleMode.TranslationOnly));

        Assert.Equal(new[] { "后一句" }, history.Lines);
    }

    [Fact]
    public void Oldest_Lines_Are_Trimmed_At_Capacity()
    {
        var history = new SubtitleHistory(2);

        Assert.True(history.Append(
            new[]
            {
                Segment("u-000001", SegmentState.Completed, "一", 0),
                Segment("u-000002", SegmentState.Completed, "二", 1),
                Segment("u-000003", SegmentState.Completed, "三", 2),
            },
            SubtitleMode.TranslationOnly));

        Assert.Equal(new[] { "二", "三" }, history.Lines);
        Assert.Equal(2, history.Count);
    }

    [Fact]
    public void Off_Produces_No_Lines_And_Backfills_When_Enabled()
    {
        var history = new SubtitleHistory();
        var segments = new[]
        {
            Segment("u-000001", SegmentState.Completed, "一", 0),
            Segment("u-000002", SegmentState.Completed, "二", 1),
        };

        Assert.False(history.Append(segments, SubtitleMode.Off));
        Assert.Empty(history.Lines);

        Assert.True(history.Append(segments, SubtitleMode.TranslationOnly));
        Assert.Equal(new[] { "一", "二" }, history.Lines);
    }

    [Fact]
    public void Clear_Empties_History_And_Resets_Order()
    {
        var history = new SubtitleHistory();
        var segments = new[] { Segment("u-000001", SegmentState.Completed, "一", 0) };

        history.Append(segments, SubtitleMode.TranslationOnly);
        history.Clear();

        Assert.Empty(history.Lines);
        Assert.True(history.Append(segments, SubtitleMode.TranslationOnly));
        Assert.Equal(new[] { "一" }, history.Lines);
    }

    [Fact]
    public void Capacity_Must_Be_Positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubtitleHistory(0));
    }
}
