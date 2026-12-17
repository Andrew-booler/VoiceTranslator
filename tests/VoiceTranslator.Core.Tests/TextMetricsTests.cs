using VoiceTranslator.Core.Eval;

namespace VoiceTranslator.Core.Tests;

public sealed class TextMetricsTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("你好，世界！", "你好世界")]
    [InlineData(" 你好 世界 ", "你好世界")]
    [InlineData("Japan's Nuclear Agency.", "japansnuclearagency")]
    public void NormalizeForCer_Keeps_Only_Letters_And_Digits(string? text, string expected)
    {
        Assert.Equal(expected, TextMetrics.NormalizeForCer(text));
    }

    [Fact]
    public void TokenizeForWer_Lowercases_And_Keeps_Apostrophes_Inside_Words()
    {
        var tokens = TextMetrics.TokenizeForWer("Japan's nuclear agency, \"don\u2019t\" stop!");

        Assert.Equal(new[] { "japan's", "nuclear", "agency", "don't", "stop" }, tokens);
    }

    [Fact]
    public void Cer_Is_Zero_When_Identical_After_Normalization()
    {
        var result = TextMetrics.Cer("今天天气很好。", "今天 天气 很好");

        Assert.Equal(0, result.Edits);
        Assert.Equal(6, result.ReferenceUnits);
        Assert.Equal(0, result.Rate, 6);
    }

    [Fact]
    public void Cer_Counts_Substitution_Insertion_And_Deletion()
    {
        Assert.Equal(new TextErrorCount(1, 4), TextMetrics.Cer("今天天气", "今天天汽"));
        Assert.Equal(new TextErrorCount(2, 4), TextMetrics.Cer("今天天气", "今天天汽很"));
        Assert.Equal(new TextErrorCount(1, 4), TextMetrics.Cer("今天天气", "今天天"));
    }

    [Fact]
    public void Wer_Uses_Word_Units_And_Empty_Reference_Is_Not_Measurable()
    {
        Assert.Equal(new TextErrorCount(1, 6), TextMetrics.Wer("all nouns begin with a letter", "all nouns begin with a letters"));
        Assert.Equal(new TextErrorCount(2, 6), TextMetrics.Wer("all nouns begin with a letter", "all noun begins with a letter"));
        Assert.False(TextMetrics.Wer("", "anything").HasReference);
        Assert.Equal(0, TextMetrics.Cer("", "").Rate);
        Assert.False(TextMetrics.Cer("", "有文本").HasReference);
    }

    [Fact]
    public void Levenshtein_Handles_Empty_Sequences()
    {
        Assert.Equal(3, TextMetrics.Levenshtein(Array.Empty<char>(), "abc".ToCharArray()));
        Assert.Equal(2, TextMetrics.Levenshtein("ab".ToCharArray(), Array.Empty<char>()));
        Assert.Equal(0, TextMetrics.Levenshtein(Array.Empty<char>(), Array.Empty<char>()));
    }

    [Fact]
    public void Percentile_Uses_Nearest_Rank()
    {
        var values = new[] { 4.0, 1.0, 3.0, 2.0 };

        Assert.Equal(2, TextMetrics.Percentile(values, 50));
        Assert.Equal(4, TextMetrics.Percentile(values, 95));
        Assert.Equal(4, TextMetrics.Percentile(values, 100));
        Assert.Equal(7, TextMetrics.Percentile(new[] { 7.0 }, 95));
    }
}
