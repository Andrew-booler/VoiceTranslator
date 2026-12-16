namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 段的状态。迁移规则（只允许相邻推进，跳阶段一律拒绝）见 docs/翻译流水线设计.md §1.2。
/// </summary>
public enum SegmentState
{
    /// <summary>切句完成、等待识别。</summary>
    Captured,

    Recognizing,
    Recognized,
    Translating,
    Translated,
    Synthesizing,
    Playing,

    /// <summary>终态：译文已播完；不播报模式下译文产出即到此状态（FR-407）。</summary>
    Completed,

    /// <summary>终态：未产出结果就结束，原因见 <see cref="SegmentDropReason"/>。</summary>
    Dropped,
}

/// <summary>
/// 段被丢弃的原因，口径见 docs/翻译流水线设计.md §1.3。
/// 切句阶段的「静音抑制」与「过短段」不产生段，因此不在此枚举内。
/// </summary>
public enum SegmentDropReason
{
    /// <summary>识别文本为空或仅标点（FR-206）。</summary>
    EmptyText,

    /// <summary>识别失败或超时（FR-205）。</summary>
    RecognitionFailed,

    /// <summary>回声抑制命中（FR-107、D-17）。</summary>
    EchoSuppressed,

    /// <summary>翻译失败（FR-304）。</summary>
    TranslationFailed,

    /// <summary>合成失败或首包超时（FR-401、FR-507）。</summary>
    SynthesisFailed,

    /// <summary>待播积压，丢弃最旧段（FR-404）。</summary>
    PlaybackBacklog,

    /// <summary>切句 → 识别的段通道已满，最旧段被挤出（docs/翻译流水线设计.md §4.1）。</summary>
    ChannelBacklog,

    /// <summary>所在阶段处于熔断暂停期，段未被处理（FR-507、docs/翻译流水线设计.md §5.2）。</summary>
    StagePaused,

    /// <summary>会话停止或被取消。</summary>
    SessionStopped,
}
