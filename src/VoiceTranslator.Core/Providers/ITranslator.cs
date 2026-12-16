using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Providers;

/// <summary>
/// 翻译客户端（D-03 第二段，主选 qwen-mt-flash）。
/// 按段整段翻译，整段译文即 FR-303 的「首包」（D-11）。
/// </summary>
public interface ITranslator
{
    /// <summary>翻译一段原文；失败或结果不可用（空串、仅标点、带「翻译：」前缀）抛 <see cref="ProviderException"/>。</summary>
    Task<string> TranslateAsync(
        string sourceText,
        Language sourceLanguage,
        Language targetLanguage,
        CancellationToken cancellationToken);
}
