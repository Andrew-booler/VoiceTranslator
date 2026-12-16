namespace VoiceTranslator.Core.Pipeline;

public enum SegmentState
{
    Captured,
    Recognizing,
    Recognized,
    Translating,
    Translated,
    Synthesizing,
    Playing,
    Completed,
    Dropped,
}

/// <summary>
/// 段：管线的最小处理单位（需求 §2）。M0 只定义数据形态，状态迁移约束在 M1/M2 随管线实现补齐。
/// </summary>
public sealed record Segment(string Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt)
{
    public SegmentState State { get; init; } = SegmentState.Captured;

    public string? SourceText { get; init; }

    public string? TranslatedText { get; init; }

    public string? FailureReason { get; init; }
}
