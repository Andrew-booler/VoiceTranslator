namespace VoiceTranslator.Core.Providers;

/// <summary>
/// 服务端断句产出的一个送翻单元（提前送翻的核心信号，D-03 修订）。
/// 它不是本地切出来的音频段：音频是持续送入的长流，切分点由服务端的 <c>sentence_end</c> 决定，
/// 因此「送翻单元」与「音频缓冲块」不再一一对应，音频区间由识别协调器按终结时刻回推。
/// </summary>
/// <param name="Text">该单元的服务端终结文本（完整句，不是中间结果）。</param>
/// <param name="SentenceId">服务端句子序号；同一识别任务内递增，仅用于日志与去重。</param>
public sealed record RecognitionUnit(string Text, int SentenceId);

/// <summary>
/// 流式识别客户端（提前送翻）：一次 <see cref="StartStreamingSessionAsync"/> 对应一个长期识别任务，
/// 调用方持续送音频，由服务端按 <c>max_sentence_silence</c> 断句并逐个产出 <see cref="RecognitionUnit"/>，
/// 不再要求本地先切段、再逐段建任务（D-16 的连接复用口径不变：任务之间复用同一连接）。
/// </summary>
public interface IStreamingSpeechRecognizer : ISpeechRecognizer
{
    /// <summary>开启一个持续识别的会话；音频由 <see cref="IStreamingRecognitionSession.SendAsync"/> 持续送入。</summary>
    Task<IStreamingRecognitionSession> StartStreamingSessionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 一次持续识别会话。音频按实时节奏持续送入，服务端每判定一句就产出一个送翻单元；
/// 调用方可以在不结束会话的情况下反复调用 <see cref="WaitForUnitAsync"/>。
/// 10 秒强制截断与会话停止都通过 <see cref="FinishAsync"/> 结束当前任务并取回尚未成句的尾段。
/// </summary>
public interface IStreamingRecognitionSession : IAsyncDisposable
{
    /// <summary>送入 16kHz / 单声道 / 16bit PCM；中间结果只用于内部缓冲，不对外暴露（FR-201）。</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);

    /// <summary>
    /// 等待下一个送翻单元；收到 <c>sentence_end</c> 且文本非空时返回。
    /// 会话已结束（服务端终结、任务失败或已调用 <see cref="FinishAsync"/>）时返回 null。
    /// </summary>
    Task<RecognitionUnit?> WaitForUnitAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 结束当前识别任务（<c>finish-task</c>）并等待服务端终结，返回尚未作为单元产出的尾段文本；
    /// 空串表示没有新增文本（例如句尾已在 <c>sentence_end</c> 中送出）。会话随即结束，连接仍可复用。
    /// </summary>
    Task<string> FinishAsync(CancellationToken cancellationToken);

    /// <summary>识别任务失败的原因；正常结束为 null。</summary>
    Exception? Failure { get; }
}
