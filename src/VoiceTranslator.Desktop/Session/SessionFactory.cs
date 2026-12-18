using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;

namespace VoiceTranslator.Desktop.Session;

/// <summary>
/// 界面会话的供应商装配（M3）：与 <c>--verify-session --real</c> 使用同一组阿里云客户端，
/// 不提供替身——密钥未齐备时由界面直接提示，而不是悄悄跑替身让用户误以为已翻译（FR-602）。
/// </summary>
internal static class SessionFactory
{
    public static (ISpeechRecognizer Recognizer, ITranslator Translator, IReadOnlyList<ISpeechSynthesizer> Synthesizers) CreateReal(
        AppConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var providers = configuration.Providers;
        if (!string.Equals(providers.Asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException($"providers.asr.type={providers.Asr.Type}，当前只实现 aliyun（D-12）。");
        }

        var recognizer = new AliyunSpeechRecognizer(
            providers.Asr.ApiKey,
            AliyunSpeechRecognizer.DefaultModel,
            ResolveEndpoint(providers.Asr.Endpoint, AliyunSpeechRecognizer.DefaultEndpoint),
            providers.Asr.MaxSentenceSilence);
        var translator = new AliyunTranslator(providers.Mt.ApiKey, providers.Mt.Type);

        var synthesizers = new List<ISpeechSynthesizer>();
        if (configuration.Audio.Output.Speak)
        {
            // 不播报模式（FR-407）不创建 TTS 客户端，避免任何 TTS 连接与费用。
            for (var index = 0; index < providers.Tts.Concurrency; index++)
            {
                synthesizers.Add(new AliyunSpeechSynthesizer(
                    providers.Tts.ApiKey,
                    providers.Tts.Type,
                    providers.Tts.Voice,
                    providers.Tts.Speed));
            }
        }

        return (recognizer, translator, synthesizers);
    }

    /// <summary>源语言决定固定语言对（D-04）。</summary>
    private static Uri ResolveEndpoint(string endpoint, Uri fallback) =>
        string.IsNullOrWhiteSpace(endpoint) ? fallback : new Uri(endpoint);
}
