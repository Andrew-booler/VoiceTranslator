using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Stub;

namespace VoiceTranslator.Core.Tests;

public sealed class StubProvidersTests
{
    [Fact]
    public async Task Recognizer_Returns_Text_And_Counts_Received_Bytes()
    {
        await using var recognizer = new StubSpeechRecognizer("今天天气很好。");
        await using var session = await recognizer.StartSessionAsync(CancellationToken.None);

        await session.SendAsync(new byte[1600], CancellationToken.None);
        await session.SendAsync(new byte[1600], CancellationToken.None);
        var text = await session.FinishAsync(CancellationToken.None);

        Assert.Equal("今天天气很好。", text);
        Assert.Equal(1, recognizer.SessionCount);
        Assert.Equal(3200, recognizer.ReceivedBytes);
    }

    [Fact]
    public async Task Recognizer_Honors_Cancellation_As_Timeout()
    {
        await using var recognizer = new StubSpeechRecognizer("不会返回") { FinishDelay = TimeSpan.FromSeconds(30) };
        await using var session = await recognizer.StartSessionAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.FinishAsync(timeout.Token));
    }

    [Fact]
    public async Task Recognizer_Can_Return_Empty_Text()
    {
        await using var recognizer = new StubSpeechRecognizer(string.Empty);
        await using var session = await recognizer.StartSessionAsync(CancellationToken.None);

        Assert.Equal(string.Empty, await session.FinishAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Recognizer_Can_Inject_Failure()
    {
        await using var recognizer = new StubSpeechRecognizer("今天天气很好。") { FailOnFinish = true };
        await using var session = await recognizer.StartSessionAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ProviderException>(() => session.FinishAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Translator_Returns_Text_And_Records_Call()
    {
        var translator = new StubTranslator("The weather is nice today.");

        var translated = await translator.TranslateAsync("今天天气很好。", Language.Zh, Language.En, CancellationToken.None);

        Assert.Equal("The weather is nice today.", translated);
        Assert.Equal(1, translator.CallCount);
        Assert.Equal("今天天气很好。", translator.LastSourceText);
    }

    [Fact]
    public async Task Translator_Can_Inject_Failure()
    {
        var translator = new StubTranslator("不会返回") { Fail = true };

        await Assert.ThrowsAsync<ProviderException>(
            () => translator.TranslateAsync("今天天气很好。", Language.Zh, Language.En, CancellationToken.None));
    }

    [Fact]
    public async Task Synthesizer_Yields_Frames_With_Configured_Size()
    {
        await using var synthesizer = new StubSpeechSynthesizer(frameCount: 4, frameBytes: 320);
        var sizes = new List<int>();

        await foreach (var frame in synthesizer.SynthesizeAsync("Hello.", CancellationToken.None))
        {
            sizes.Add(frame.Length);
        }

        Assert.Equal(new[] { 320, 320, 320, 320 }, sizes);
        Assert.Equal("Hello.", synthesizer.LastText);
    }
}
