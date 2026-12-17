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
    [Fact]
    public void Blank_Lines_Are_Ignored()
    {
        var history = new SubtitleHistory();
        history.Add(null);
        history.Add(string.Empty);
        history.Add("   ");
        history.Add("Hello");

        Assert.Equal(new[] { "Hello" }, history.Lines);
    }

    [Fact]
    public void Oldest_Lines_Are_Trimmed_At_Capacity()
    {
        var history = new SubtitleHistory(3);
        for (var index = 1; index <= 5; index++)
        {
            history.Add($"line-{index}");
        }

        Assert.Equal(new[] { "line-3", "line-4", "line-5" }, history.Lines);
        Assert.Equal(3, history.Count);
    }

    [Fact]
    public void Clear_Empties_History()
    {
        var history = new SubtitleHistory();
        history.Add("Hello");
        history.Clear();

        Assert.Empty(history.Lines);
    }

    [Fact]
    public void Capacity_Must_Be_Positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubtitleHistory(0));
    }
}
