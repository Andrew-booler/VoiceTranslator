using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 段的逐段原始打点投影（FR-702）：字段与 <see cref="Segment"/> 的既有打点一一对应，不新增采集点、不改段状态机。
/// 所有时刻都是「相对采集开始」的毫秒整数（会话单调时钟，NFR-11）；打点缺失一律 null，禁止用 0 代替
/// （0 是首单元 <see cref="Segment.PcmStart"/> 的合法值）。
/// <para>
/// 派生量（SL/CF/TL 与各阶段耗时）全部是这些毫秒字段的纯函数：导出里既写原始打点也写派生值，
/// 但派生值必须能由原始打点按同一公式重算（取证校验据此证伪任何把结果写死的实现）。
/// </para>
/// </summary>
public sealed record SegmentTiming(
    string SegmentId,
    string State,
    SegmentDropReason? DropReason,
    string? DropDetail,
    bool ForcedTruncation,
    int PcmStartMs,
    int PcmEndMs,
    string PcmEndBasis,
    int? CommitTriggeredAtMs,
    int? RecognitionStartedAtMs,
    int? RecognitionCompletedAtMs,
    int? TranslationStartedAtMs,
    int? TranslationCompletedAtMs,
    int? SynthesisStartedAtMs,
    int? SynthesisFirstFrameAtMs,
    int? FirstPlaybackFrameSubmittedAtMs,
    int? EndedAtMs,
    string? SourceText,
    string? TranslatedText,
    string? EchoStrategy = null)
{
    /// <summary>段状态在导出里的取值：只有完成与丢弃两种（非终态段不导出）。</summary>
    public const string StateCompleted = "completed";

    public const string StateDropped = "dropped";

    /// <summary>段音频时长（毫秒），用于过滤超短段。</summary>
    public int DurationMs => PcmEndMs - PcmStartMs;

    /// <summary>SL_est：首帧译文送入设备 − 源语音结束（估计值，估计来源见 <see cref="PcmEndBasis"/>）。</summary>
    public int? SlEstMs => FirstPlaybackFrameSubmittedAtMs is { } submitted ? submitted - PcmEndMs : null;

    /// <summary>CF：首帧译文送入设备 − 送翻信号产生时刻（逐段识别路径没有该打点，为 null）。</summary>
    public int? CommitToFirstFrameMs =>
        FirstPlaybackFrameSubmittedAtMs is { } submitted && CommitTriggeredAtMs is { } commit
            ? submitted - commit
            : null;

    /// <summary>TL_est：译文产出 − 源语音结束（不播报会话的替代口径）。</summary>
    public int? TlEstMs =>
        TranslationCompletedAtMs is { } translated ? translated - PcmEndMs : null;

    /// <summary>
    /// 「识别完成 − 源语音结束」：提前送翻下识别打点都在提交瞬间，该值≈0，不代表真实识别耗时；
    /// 真实「等识别」应看 <see cref="CommitTriggeredAtMs"/> − <see cref="PcmEndMs"/>。
    /// </summary>
    public int? AsrFinalizeMs =>
        RecognitionCompletedAtMs is { } recognized ? recognized - PcmEndMs : null;

    public int? MtMs =>
        TranslationCompletedAtMs is { } completed && TranslationStartedAtMs is { } started
            ? completed - started
            : null;

    public int? TtsFirstPacketMs =>
        SynthesisFirstFrameAtMs is { } firstFrame && TranslationCompletedAtMs is { } translated
            ? firstFrame - translated
            : null;

    public int? PlayStartMs =>
        FirstPlaybackFrameSubmittedAtMs is { } submitted && SynthesisFirstFrameAtMs is { } firstFrame
            ? submitted - firstFrame
            : null;

    /// <summary>段全生命周期：终态时刻 − 段音频起点。</summary>
    public int? TotalMs => EndedAtMs is { } ended ? ended - PcmStartMs : null;

    /// <summary>NFR-02 的单段不达标计数：SL 估计值超过 4s。</summary>
    public bool Over4s => SlEstMs is > 4000;

    /// <summary>
    /// 把段投影成导出记录；非终态段抛 <see cref="InvalidOperationException"/>（导出只处理已完成/已丢弃的段）。
    /// </summary>
    public static SegmentTiming FromSegment(Segment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        var state = segment.State switch
        {
            SegmentState.Completed => StateCompleted,
            SegmentState.Dropped => StateDropped,
            _ => throw new InvalidOperationException($"段 {segment.Id} 当前为 {segment.State}，只有终态段可以导出。"),
        };

        return new SegmentTiming(
            segment.Id,
            state,
            segment.DropReason,
            segment.DropDetail,
            segment.ForcedTruncation,
            ToMilliseconds(segment.PcmStart),
            ToMilliseconds(segment.PcmEnd),
            DescribePcmEndBasis(segment),
            ToMilliseconds(segment.CommitTriggeredAt),
            ToMilliseconds(segment.RecognitionStartedAt),
            ToMilliseconds(segment.RecognitionCompletedAt),
            ToMilliseconds(segment.TranslationStartedAt),
            ToMilliseconds(segment.TranslationCompletedAt),
            ToMilliseconds(segment.SynthesisStartedAt),
            ToMilliseconds(segment.SynthesisFirstFrameAt),
            ToMilliseconds(segment.FirstPlaybackFrameSubmittedAt),
            ToMilliseconds(segment.EndedAt),
            segment.SourceText,
            segment.TranslatedText);
    }

    /// <summary>
    /// <c>PcmEnd</c> 的来源，把「口径」写进数据而不是代码分支：由既有打点推导，强制截断/停止尾段 → <c>forced-truncation</c>；
    /// 提前送翻的自然断句（有送翻信号打点）→ <c>server-sentence-end</c>；其余（本地切段路径）→ <c>local-vad</c>。
    /// 契约里的 <c>stop-flush</c> 与 <c>split-share</c> 目前无法从段打点区分（都在 <see cref="Segment.ForcedTruncation"/> 里），
    /// 待段契约补打点后再细分，本方法不新增字段代替。
    /// </summary>
    public static string DescribePcmEndBasis(Segment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.ForcedTruncation)
        {
            return "forced-truncation";
        }

        return segment.CommitTriggeredAt is null ? "local-vad" : "server-sentence-end";
    }

    /// <summary>时刻四舍五入为毫秒整数（导出与打印统一口径，避免浮点秒噪声）。</summary>
    public static int ToMilliseconds(TimeSpan value) =>
        (int)Math.Round(value.TotalMilliseconds, MidpointRounding.AwayFromZero);

    /// <summary>可空时刻的四舍五入；null 保持 null（缺失打点不得变成 0）。</summary>
    public static int? ToMilliseconds(TimeSpan? value) => value is { } time ? ToMilliseconds(time) : null;

    /// <summary>
    /// 段级首帧延迟的唯一算法：两端各自取毫秒整数后相减。TSV「首帧延迟(毫秒)」与 JSONL <c>slEstMs</c>
    /// 都调它，保证「文件里能算出的数字 = 报告里的数字」，两次舍入也不会差 1ms（FR-702）。
    /// </summary>
    public static int? PlaybackLatencyMs(TimeSpan pcmEnd, TimeSpan? firstPlaybackFrameSubmittedAt) =>
        firstPlaybackFrameSubmittedAt is { } submitted
            ? ToMilliseconds(submitted) - ToMilliseconds(pcmEnd)
            : null;
}
