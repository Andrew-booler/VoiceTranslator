using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

public sealed class EchoSuppressorTests
{
    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static PlaybackRecord Record(double startSeconds, double endSeconds, string source = "今天天气很好", string translated = "The weather is nice today") =>
        new(source, translated, S(startSeconds), S(endSeconds));

    [Fact]
    public void Window_Suppresses_Capture_Inside_Playback()
    {
        var suppressor = new PlaybackWindowEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        var decision = suppressor.Evaluate("任意文本", S(11.9));

        Assert.True(decision.IsEcho);
        Assert.Equal(EchoSuppressionStrategy.PlaybackWindow, decision.Strategy);
    }

    [Theory]
    [InlineData(9.95)] // 起点前推 100ms 内
    [InlineData(12.4)] // 终点后延 500ms 内
    public void Window_Suppresses_Inside_Guards(double capturedSeconds)
    {
        var suppressor = new PlaybackWindowEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        Assert.True(suppressor.Evaluate("任意文本", S(capturedSeconds)).IsEcho);
    }

    [Theory]
    [InlineData(9.8)]
    [InlineData(12.6)]
    public void Window_Accepts_Outside_Guards(double capturedSeconds)
    {
        var suppressor = new PlaybackWindowEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        var decision = suppressor.Evaluate("任意文本", S(capturedSeconds));

        Assert.False(decision.IsEcho);
        Assert.Null(decision.Strategy);
    }

    [Fact]
    public void Window_Forgets_Oldest_Record_When_Capacity_Reached()
    {
        var suppressor = new PlaybackWindowEchoSuppressor(capacity: 2);
        suppressor.RegisterPlayback(Record(1, 2));
        suppressor.RegisterPlayback(Record(10, 11));
        suppressor.RegisterPlayback(Record(20, 21));

        Assert.False(suppressor.Evaluate("任意文本", S(1.5)).IsEcho);
        Assert.True(suppressor.Evaluate("任意文本", S(10.5)).IsEcho);
        Assert.True(suppressor.Evaluate("任意文本", S(20.5)).IsEcho);
    }

    [Fact]
    public void Window_Constructor_Rejects_Non_Positive_Capacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackWindowEchoSuppressor(capacity: 0));
    }

    [Fact]
    public void Similarity_Suppresses_Partial_Echo_Of_Source_Text()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        var decision = suppressor.Evaluate("今天天气很好啊", S(12.2));

        Assert.True(decision.IsEcho);
        Assert.Equal(EchoSuppressionStrategy.TextSimilarity, decision.Strategy);
    }

    [Fact]
    public void Similarity_Suppresses_Echo_Of_Played_Translation()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12, "good morning everyone", "大家早上好"));

        var decision = suppressor.Evaluate("大家早上好啊", S(12.2));

        Assert.True(decision.IsEcho);
        Assert.Equal(EchoSuppressionStrategy.TextSimilarity, decision.Strategy);
    }

    [Fact]
    public void Similarity_Accepts_Unrelated_Text()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        Assert.False(suppressor.Evaluate("会议改到下午三点", S(12.2)).IsEcho);
    }

    [Fact]
    public void Similarity_Ignores_Records_Outside_Lookback()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12));

        Assert.False(suppressor.Evaluate("今天天气很好", S(30)).IsEcho);
    }

    [Fact]
    public void Similarity_Ignores_Short_Text()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(10, 12, "好的", "OK"));

        // 归一化后不足 4 字符：只靠时间窗，不做文本去重，避免误抑口头语。
        Assert.False(suppressor.Evaluate("好的", S(12.2)).IsEcho);
    }

    [Fact]
    public void Similarity_Ignores_Records_Not_Yet_Played()
    {
        var suppressor = new TextSimilarityEchoSuppressor();
        suppressor.RegisterPlayback(Record(20, 21));

        Assert.False(suppressor.Evaluate("今天天气很好", S(10)).IsEcho);
    }

    [Fact]
    public void Similarity_Threshold_Is_Configurable()
    {
        var strict = new TextSimilarityEchoSuppressor();
        var loose = new TextSimilarityEchoSuppressor(threshold: 0.6);

        foreach (var suppressor in new[] { strict, loose })
        {
            suppressor.RegisterPlayback(Record(10, 12));
        }

        // 包含度恰好 0.6：默认阈值 0.8 放行，阈值 0.6 判为回声。
        Assert.False(strict.Evaluate("今天天气真好", S(12.2)).IsEcho);
        Assert.True(loose.Evaluate("今天天气真好", S(12.2)).IsEcho);
    }

    [Fact]
    public void Similarity_Constructor_Rejects_Out_Of_Range_Threshold_Or_Capacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSimilarityEchoSuppressor(threshold: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSimilarityEchoSuppressor(threshold: 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextSimilarityEchoSuppressor(capacity: 0));
    }

    [Fact]
    public void Chain_Returns_First_Hit_And_Forwards_Playback()
    {
        var chain = new EchoSuppressorChain(new IEchoSuppressor[]
        {
            new PlaybackWindowEchoSuppressor(),
            new TextSimilarityEchoSuppressor(),
        });
        chain.RegisterPlayback(Record(10, 12));

        var duringPlayback = chain.Evaluate("今天天气很好啊", S(12.2));
        var afterWindow = chain.Evaluate("今天天气很好啊", S(14));

        Assert.Equal(EchoSuppressionStrategy.PlaybackWindow, duringPlayback.Strategy);
        Assert.Equal(EchoSuppressionStrategy.TextSimilarity, afterWindow.Strategy);
    }

    [Fact]
    public void Chain_Without_Strategies_Accepts()
    {
        var chain = new EchoSuppressorChain(Array.Empty<IEchoSuppressor>());

        Assert.False(chain.Evaluate("今天天气很好", S(1)).IsEcho);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Both_Strategies_Accept_Blank_Text(string text)
    {
        var window = new PlaybackWindowEchoSuppressor();
        var similarity = new TextSimilarityEchoSuppressor();

        Assert.False(window.Evaluate(text, S(1)).IsEcho);
        Assert.False(similarity.Evaluate(text, S(1)).IsEcho);
    }
}
