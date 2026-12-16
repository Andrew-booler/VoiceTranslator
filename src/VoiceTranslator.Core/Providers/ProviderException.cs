namespace VoiceTranslator.Core.Providers;

/// <summary>
/// 供应商侧失败：协议错误、鉴权失败、限流、返回空结果等。
/// 超时以 <see cref="OperationCanceledException"/> 传播，由调用方按 docs/模型与供应商.md §6 的降级表判定。
/// 消息只包含错误码与说明，不含密钥（NFR-08）。
/// </summary>
public sealed class ProviderException : Exception
{
    public ProviderException(string provider, string message, Exception? innerException = null)
        : base($"[{provider}] {message}", innerException)
    {
        Provider = provider;
    }

    /// <summary>阶段名：ASR / MT / TTS。</summary>
    public string Provider { get; }
}
