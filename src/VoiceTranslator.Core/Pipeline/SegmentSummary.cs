namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 段的只读快照（NFR-11）：界面轮询时不直接摸可变的 <see cref="Segment"/>，
/// 每次采样只把当前字段投影成不可变记录，避免跨线程读到半更新状态。
/// 字段口径与 <see cref="Segment"/> 一致。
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
    TimeSpan PcmEnd);
