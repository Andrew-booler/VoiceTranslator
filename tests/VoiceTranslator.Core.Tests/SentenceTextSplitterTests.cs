using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// 定稿文本按句拆分（强制截断 / 停止尾段）：一句一条字幕，且不改写、不合并原文。
/// </summary>
public sealed class SentenceTextSplitterTests
{
    [Fact]
    public void Splits_Chinese_Sentences_Keeping_Punctuation()
    {
        var pieces = SentenceTextSplitter.Split("今天天气很好。我们下午去公园散步。顺便买点水果");

        Assert.Equal(new[] { "今天天气很好。", "我们下午去公园散步。", "顺便买点水果" }, pieces);
    }

    [Fact]
    public void Splits_English_Sentences_On_Sentence_End()
    {
        var pieces = SentenceTextSplitter.Split(
            "Five times. You gotta practice a lot. Okay, so some sentences are gonna be easy.");

        Assert.Equal(
            new[] { "Five times.", "You gotta practice a lot.", "Okay, so some sentences are gonna be easy." },
            pieces);
    }

    [Fact]
    public void Keeps_Abbreviations_And_Decimals_In_One_Sentence()
    {
        var pieces = SentenceTextSplitter.Split("Mr. Smith paid 3.5 dollars. Then he left.");

        Assert.Equal(new[] { "Mr. Smith paid 3.5 dollars.", "Then he left." }, pieces);
    }

    [Fact]
    public void Closing_Quote_Stays_With_Previous_Sentence()
    {
        var pieces = SentenceTextSplitter.Split("He said \"go.\" Then he left.");

        Assert.Equal(new[] { "He said \"go.\"", "Then he left." }, pieces);
    }

    [Fact]
    public void Keeps_Trailing_Fragment_As_Its_Own_Sentence()
    {
        // 截断点造成的残句照常送出，但不与相邻完整句合并。
        var pieces = SentenceTextSplitter.Split("This is one. And a half");

        Assert.Equal(new[] { "This is one.", "And a half" }, pieces);
    }

    [Fact]
    public void Text_Without_Sentence_End_Is_Single_Piece()
    {
        Assert.Equal(new[] { "没收尾的一句" }, SentenceTextSplitter.Split("  没收尾的一句  "));
    }

    [Fact]
    public void Empty_Text_Produces_Nothing()
    {
        Assert.Empty(SentenceTextSplitter.Split("   "));
        Assert.Empty(SentenceTextSplitter.Split(null));
    }
}
