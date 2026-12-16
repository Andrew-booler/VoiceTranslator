using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

public sealed class SegmentTests
{
    private static Segment NewSegment() => new("s-000001", Language.Zh, TimeSpan.Zero, Ms(1500));

    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    [Fact]
    public void New_Segment_Is_Captured_Without_Text_Or_Latency()
    {
        var segment = NewSegment();

        Assert.Equal(SegmentState.Captured, segment.State);
        Assert.Null(segment.SourceText);
        Assert.Null(segment.TranslatedText);
        Assert.Null(segment.DropReason);
        Assert.Null(segment.Latency);
        Assert.Equal(TimeSpan.Zero, segment.PcmStart);
        Assert.Equal(Ms(1500), segment.PcmEnd);
    }

    [Theory]
    [InlineData(Language.Zh, Language.En)]
    [InlineData(Language.En, Language.Zh)]
    public void Target_Language_Follows_Source_Language(Language source, Language target)
    {
        var segment = new Segment("s-1", source, TimeSpan.Zero, Ms(500));

        Assert.Equal(target, segment.TargetLanguage);
    }

    [Theory]
    [InlineData("", 0, 1000)]
    [InlineData("   ", 0, 1000)]
    [InlineData("s-1", 1000, 1000)]
    [InlineData("s-1", 2000, 1000)]
    public void Constructor_Rejects_Invalid_Id_Or_Time_Range(string id, double startMs, double endMs)
    {
        Assert.ThrowsAny<ArgumentException>(() => new Segment(id, Language.Zh, Ms(startMs), Ms(endMs)));
    }

    [Fact]
    public void Happy_Path_Records_Stage_Timestamps_And_Latency()
    {
        var segment = NewSegment();

        segment.Advance(SegmentState.Recognizing, Ms(1500));
        segment.Advance(SegmentState.Recognized, Ms(1560));
        segment.SetSourceText("今天天气很好。");
        segment.Advance(SegmentState.Translating, Ms(1565));
        segment.Advance(SegmentState.Translated, Ms(1920));
        segment.SetTranslatedText("The weather is nice today.");
        segment.Advance(SegmentState.Synthesizing, Ms(1925));
        segment.MarkSynthesisFirstFrame(Ms(2260));
        segment.Advance(SegmentState.Playing, Ms(2270));
        segment.Advance(SegmentState.Completed, Ms(4900));

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.Equal(Ms(1560), segment.RecognitionCompletedAt);
        Assert.Equal(Ms(1920), segment.TranslationCompletedAt);
        Assert.Equal(Ms(2260), segment.SynthesisFirstFrameAt);
        Assert.Equal(Ms(2270), segment.FirstPlaybackFrameSubmittedAt);
        Assert.Equal(Ms(4900), segment.EndedAt);
        Assert.Equal("今天天气很好。", segment.SourceText);
        Assert.Equal("The weather is nice today.", segment.TranslatedText);
        Assert.Equal(Ms(770), segment.Latency);
        Assert.Null(segment.DropReason);
    }

    [Theory]
    [InlineData(SegmentState.Captured, SegmentState.Recognizing)]
    [InlineData(SegmentState.Recognizing, SegmentState.Recognized)]
    [InlineData(SegmentState.Recognized, SegmentState.Translating)]
    [InlineData(SegmentState.Translating, SegmentState.Translated)]
    [InlineData(SegmentState.Translated, SegmentState.Synthesizing)]
    [InlineData(SegmentState.Synthesizing, SegmentState.Playing)]
    [InlineData(SegmentState.Playing, SegmentState.Completed)]
    public void Can_Advance_Allows_Pipeline_Order(SegmentState from, SegmentState to)
    {
        Assert.True(Segment.CanAdvance(from, to));
    }

    [Theory]
    [InlineData(SegmentState.Captured, SegmentState.Translating)]
    [InlineData(SegmentState.Captured, SegmentState.Playing)]
    [InlineData(SegmentState.Recognizing, SegmentState.Captured)]
    [InlineData(SegmentState.Translated, SegmentState.Playing)]
    [InlineData(SegmentState.Completed, SegmentState.Playing)]
    [InlineData(SegmentState.Dropped, SegmentState.Recognizing)]
    public void Can_Advance_Rejects_Skipped_Stage_Or_Regression(SegmentState from, SegmentState to)
    {
        Assert.False(Segment.CanAdvance(from, to));
    }

    [Fact]
    public void Advance_To_Illegal_State_Throws_And_Keeps_State()
    {
        var segment = NewSegment();

        Assert.Throws<InvalidOperationException>(() => segment.Advance(SegmentState.Playing, Ms(100)));
        Assert.Equal(SegmentState.Captured, segment.State);
        Assert.Null(segment.FirstPlaybackFrameSubmittedAt);
    }

    [Fact]
    public void Completed_Segment_Rejects_Further_Advance_And_Drop()
    {
        var segment = NewSegment();
        segment.Advance(SegmentState.Recognizing, Ms(1500));
        segment.Advance(SegmentState.Recognized, Ms(1560));
        segment.Advance(SegmentState.Translating, Ms(1565));
        segment.Advance(SegmentState.Translated, Ms(1920));
        segment.Advance(SegmentState.Completed, Ms(2000));

        Assert.Throws<InvalidOperationException>(() => segment.Advance(SegmentState.Synthesizing, Ms(2100)));
        Assert.Throws<InvalidOperationException>(() => segment.Drop(SegmentDropReason.SessionStopped, Ms(2100)));
    }

    [Theory]
    [InlineData(SegmentState.Captured)]
    [InlineData(SegmentState.Recognizing)]
    [InlineData(SegmentState.Recognized)]
    [InlineData(SegmentState.Translating)]
    [InlineData(SegmentState.Translated)]
    [InlineData(SegmentState.Synthesizing)]
    [InlineData(SegmentState.Playing)]
    public void Any_Active_State_Can_Be_Dropped_With_Reason(SegmentState active)
    {
        var segment = Reach(active);

        segment.Drop(SegmentDropReason.PlaybackBacklog, Ms(6000));

        Assert.Equal(SegmentState.Dropped, segment.State);
        Assert.Equal(SegmentDropReason.PlaybackBacklog, segment.DropReason);
        Assert.Equal(Ms(6000), segment.EndedAt);
        Assert.Throws<InvalidOperationException>(() => segment.Drop(SegmentDropReason.SessionStopped, Ms(6100)));
        Assert.Throws<InvalidOperationException>(() => segment.Advance(SegmentState.Completed, Ms(6100)));
    }

    [Fact]
    public void Empty_Text_Drops_Segment_After_Recognition()
    {
        var segment = NewSegment();
        segment.Advance(SegmentState.Recognizing, Ms(1500));
        segment.Advance(SegmentState.Recognized, Ms(1560));

        segment.Drop(SegmentDropReason.EmptyText, Ms(1561));

        Assert.Equal(SegmentState.Dropped, segment.State);
        Assert.Equal(SegmentDropReason.EmptyText, segment.DropReason);
        Assert.Null(segment.SourceText);
    }

    [Fact]
    public void Non_Broadcast_Completes_After_Translation_Without_Latency()
    {
        var segment = NewSegment();
        segment.Advance(SegmentState.Recognizing, Ms(1500));
        segment.Advance(SegmentState.Recognized, Ms(1560));
        segment.SetSourceText("今天天气很好。");
        segment.Advance(SegmentState.Translating, Ms(1565));
        segment.Advance(SegmentState.Translated, Ms(1920));
        segment.SetTranslatedText("The weather is nice today.");

        segment.Advance(SegmentState.Completed, Ms(1921));

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.Null(segment.Latency);
    }

    [Fact]
    public void Source_And_Translated_Text_Require_Matching_State()
    {
        var segment = NewSegment();
        Assert.Throws<InvalidOperationException>(() => segment.SetSourceText("今天天气很好。"));
        segment.Advance(SegmentState.Recognizing, Ms(1500));
        Assert.Throws<InvalidOperationException>(() => segment.SetSourceText("今天天气很好。"));

        segment.Advance(SegmentState.Recognized, Ms(1560));
        segment.SetSourceText("今天天气很好。");
        Assert.Equal("今天天气很好。", segment.SourceText);
        Assert.Throws<InvalidOperationException>(() => segment.SetTranslatedText("The weather is nice today."));

        segment.Advance(SegmentState.Translating, Ms(1565));
        segment.Advance(SegmentState.Translated, Ms(1920));
        segment.SetTranslatedText("The weather is nice today.");
        Assert.Equal("The weather is nice today.", segment.TranslatedText);
    }

    [Fact]
    public void Synthesis_First_Frame_Requires_Synthesizing_And_Is_Write_Once()
    {
        var segment = NewSegment();
        segment.Advance(SegmentState.Recognizing, Ms(1500));
        segment.Advance(SegmentState.Recognized, Ms(1560));
        segment.Advance(SegmentState.Translating, Ms(1565));
        segment.Advance(SegmentState.Translated, Ms(1920));

        Assert.Throws<InvalidOperationException>(() => segment.MarkSynthesisFirstFrame(Ms(2000)));

        segment.Advance(SegmentState.Synthesizing, Ms(1925));
        segment.MarkSynthesisFirstFrame(Ms(2260));
        Assert.Equal(Ms(2260), segment.SynthesisFirstFrameAt);
        Assert.Throws<InvalidOperationException>(() => segment.MarkSynthesisFirstFrame(Ms(2300)));
    }

    [Theory]
    [InlineData("今天天气很好。", true)]
    [InlineData("Hello, world!", true)]
    [InlineData("2026", true)]
    [InlineData("Hello", true)]
    [InlineData("，。！？", false)]
    [InlineData("...?!", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void HasTranslatableText_Rejects_Blank_Or_Punctuation_Only(string? text, bool expected)
    {
        Assert.Equal(expected, Segment.HasTranslatableText(text));
    }

    /// <summary>把段推进到指定状态，供「任意活动状态均可丢弃」的用例复用。</summary>
    private static Segment Reach(SegmentState target)
    {
        var segment = NewSegment();
        if (target == SegmentState.Captured)
        {
            return segment;
        }

        segment.Advance(SegmentState.Recognizing, Ms(1500));
        if (target == SegmentState.Recognizing)
        {
            return segment;
        }

        segment.Advance(SegmentState.Recognized, Ms(1560));
        if (target == SegmentState.Recognized)
        {
            return segment;
        }

        segment.Advance(SegmentState.Translating, Ms(1565));
        if (target == SegmentState.Translating)
        {
            return segment;
        }

        segment.Advance(SegmentState.Translated, Ms(1920));
        if (target == SegmentState.Translated)
        {
            return segment;
        }

        segment.Advance(SegmentState.Synthesizing, Ms(1925));
        if (target == SegmentState.Synthesizing)
        {
            return segment;
        }

        segment.MarkSynthesisFirstFrame(Ms(2260));
        segment.Advance(SegmentState.Playing, Ms(2270));
        return segment;
    }
}
