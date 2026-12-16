namespace VoiceTranslator.Core.Audio;

/// <summary>
/// VAD 切句与静音门限参数（docs/音频链路设计.md §4、§8）。默认值为起步值，
/// 用 ≥100 段真人语料校准后回写文档（Q-04）；所有时长按 20ms 帧对齐生效。
/// </summary>
public sealed record VadOptions
{
    public static VadOptions Default { get; } = new();

    /// <summary>语音帧门限（dBFS）：一帧 RMS 达到该值即判为语音。</summary>
    public double SpeechThresholdDbfs { get; init; } = -45;

    /// <summary>常规断句门限：连续静音达到该时长即结束当前段（FR-203）。</summary>
    public TimeSpan EndSilence { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>首段断句门限：更短，用于压低 TTFTA（Q-04、R-06）。</summary>
    public TimeSpan FirstSegmentEndSilence { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>最长段：超过即强制切分（FR-203）。</summary>
    public TimeSpan MaxSegment { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>最短有效有声时长：更短的段丢弃且不产生段（FR-203）。</summary>
    public TimeSpan MinSpeech { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>预卷：段音频在语音起点之前回填的时长，避免吃字。</summary>
    public TimeSpan PreRoll { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>送给 ASR 的段尾静音上限；该尾巴不改变 PcmEnd（§4.3）。</summary>
    public TimeSpan TailSilence { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>静音门限（dBFS）：连续低于该值达到保持时长即视为静音（FR-207）。</summary>
    public double SilenceGateDbfs { get; init; } = -50;

    /// <summary>静音保持时长：低于静音门限持续该时长后进入静音态（FR-207）。</summary>
    public TimeSpan SilenceGateHold { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>静音恢复时长：连续高于静音门限达到该时长后退出静音态（FR-207）。</summary>
    public TimeSpan SilenceGateResume { get; init; } = TimeSpan.FromMilliseconds(200);
}
