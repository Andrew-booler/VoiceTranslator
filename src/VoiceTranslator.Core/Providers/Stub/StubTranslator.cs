using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Providers.Stub;

/// <summary>翻译替身（NFR-09）：返回固定译文，可注入延迟与失败，并记录调用次数供断言。</summary>
public sealed class StubTranslator : ITranslator
{
    private readonly string _translatedText;

    public StubTranslator(string translatedText) => _translatedText = translatedText;

    public TimeSpan Delay { get; init; } = TimeSpan.Zero;

    public bool Fail { get; init; }

    public int CallCount { get; private set; }

    public string? LastSourceText { get; private set; }

    public async Task<string> TranslateAsync(
        string sourceText,
        Language sourceLanguage,
        Language targetLanguage,
        CancellationToken cancellationToken)
    {
        CallCount++;
        LastSourceText = sourceText;

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (Fail)
        {
            throw new ProviderException("MT", "替身注入的翻译失败。");
        }

        return _translatedText;
    }
}
