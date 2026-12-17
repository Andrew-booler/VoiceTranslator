namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 段的只读快照（NFR-11）：界面轮询时不直接摸可变的 <see cref="Segment"/>，
/// 每次采样只把当前字段投影成不可变记录，避免跨线程读到半更新状态。
/// 字段口径与 <see cref="Segment"/> 一致。
/// <para>
/// <c>Latency</c> 是 SL（源语音结束 → 首帧译文送入设备），不播报模式下没有播放打点、恒为 null；
/// 此时界面改用 <c>TranslationLatency</c>（源语音结束 → 译文产出）作为「最近延迟」的替代口径。
/// </para>
/// </summary>
public sealed record SegmentSummary(
    string Id,
    SegmentState State,
    string? SourceText,
    string? TranslatedText,
    SegmentDropReason? DropReason,
    string? DropDetail,
    TimeSpan? Latency,
    TimeSpan PcmStart,
    TimeSpan PcmEnd,
    TimeSpan? TranslationLatency = null);
