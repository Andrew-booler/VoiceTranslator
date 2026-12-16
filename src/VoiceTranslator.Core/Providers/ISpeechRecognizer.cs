namespace VoiceTranslator.Core.Providers;

/// <summary>
/// 流式识别客户端（D-03 第一段，主选 Fun-ASR realtime）。
/// 实现负责连接复用：一次 <see cref="StartSessionAsync"/> 对应一个识别任务（段），连接按 D-16 在段间复用。
/// </summary>
public interface ISpeechRecognizer : IAsyncDisposable
{
    Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 一次识别任务（一个语音段）。音频由调用方按实时节奏推送，因此「源语音结束」时刻由调用方掌握（SL 起算点）。
/// </summary>
public interface IRecognitionSession : IAsyncDisposable
{
    /// <summary>送入 16kHz / 单声道 / 16bit PCM。中间结果不返回，只用于内部丢弃（FR-201）。</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);

    /// <summary>结束该段输入并等待终结文本；可能返回空串，空串由调用方按 FR-206 丢弃。</summary>
    Task<string> FinishAsync(CancellationToken cancellationToken);
}
