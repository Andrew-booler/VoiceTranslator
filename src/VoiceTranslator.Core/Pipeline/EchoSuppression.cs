namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 回声抑制命中的方案，口径见 docs/翻译流水线设计.md §1.5（D-17）。
/// 方案池中的 AEC 与虚拟声卡隔离尚未实现，接入时新增枚举值即可。
/// </summary>
public enum EchoSuppressionStrategy
{
    /// <summary>策略 ①：采集时刻落在某段已播译文的时间窗（含保护带）内。</summary>
    PlaybackWindow,

    /// <summary>策略 ②：新段文本与近期已播内容（原文或译文）高度相似。</summary>
    TextSimilarity,
}

/// <summary>回声判定结果；命中时携带命中方案，供日志计数（FR-107、NFR-11）。</summary>
public readonly record struct EchoDecision(bool IsEcho, EchoSuppressionStrategy? Strategy)
{
    /// <summary>不是回声，正常进入翻译。</summary>
    public static EchoDecision Accept => new(false, null);

    /// <summary>判定为回声，按 <paramref name="strategy"/> 丢弃该段。</summary>
    public static EchoDecision Suppressed(EchoSuppressionStrategy strategy) => new(true, strategy);
}

/// <summary>
/// 一次播放登记：该段译文音频在会话单调时钟上的播放区间，以及对应的原文与译文。
/// 由播放侧在首帧进入输出设备时登记、音频播完时确定终点（见 docs/音频链路设计.md §5）。
/// </summary>
public readonly record struct PlaybackRecord(string SourceText, string TranslatedText, TimeSpan StartAt, TimeSpan EndAt);

/// <summary>
/// 回声抑制策略（D-17）：在「识别完成 → 投递翻译」之间判定该段是否为自身播放的回声。
/// 只依赖文本与单调时钟，不引用任何音频类型，后续 AEC 与虚拟声卡隔离接入同一接口。
/// </summary>
public interface IEchoSuppressor
{
    /// <summary>登记一次已发生（或正在发生）的译文播放，策略据此维护播放时间窗与已播文本。</summary>
    void RegisterPlayback(PlaybackRecord playback);

    /// <summary>
    /// 判定该段是否为回声。<paramref name="capturedAt"/> 是段的采集结束时刻（<see cref="Segment.PcmEnd"/>），
    /// 与 <see cref="PlaybackRecord"/> 使用同一会话单调时钟。
    /// </summary>
    EchoDecision Evaluate(string sourceText, TimeSpan capturedAt);
}
