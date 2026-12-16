namespace VoiceTranslator.Core.Providers;

/// <summary>
/// 流式合成客户端（D-03 第三段，主选 qwen-audio-3.1-tts-flash）。
/// 逐帧返回 16kHz / 单声道 / 16bit PCM，首帧即可送入播放（FR-401），不等整段合成完成。
/// </summary>
public interface ISpeechSynthesizer : IAsyncDisposable
{
    IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, CancellationToken cancellationToken);
}
