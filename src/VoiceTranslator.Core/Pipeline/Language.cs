namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 管线支持的语言（D-04）。MVP 只做固定语言方向，语言方向由源语言唯一确定，不做自动语种识别。
/// </summary>
public enum Language
{
    Zh,
    En,
}
