namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 段音频区间的来源（FR-702 的 <c>pcmEndBasis</c> 唯一来源，契约 §10.10 E-8）。
/// 取值决定 <c>PcmEnd</c> 的口径：只有 <see cref="LocalVad"/> 与 <see cref="ServerSentenceEnd"/> 的终点
/// 来自语音结束判定；<see cref="ForcedTruncation"/>、<see cref="StopFlush"/>、<see cref="SplitShare"/>
/// 的终点是截断点、冲刷点或按字数比例分摊的估计，SL 不代表真实延迟。
/// </summary>
public enum SegmentAudioOrigin
{
    /// <summary>本地 VAD 切出的语音起止（逐段识别路径）。</summary>
    LocalVad,

    /// <summary>服务端 <c>sentence_end</c> 回推（已送音频偏移 − 断句静音阈值）。</summary>
    ServerSentenceEnd,

    /// <summary>10s 音频上限截断点。</summary>
    ForcedTruncation,

    /// <summary>会话停止时 <c>finish-task</c> 冲刷出的尾段。</summary>
    StopFlush,

    /// <summary>多句定稿文本按字数比例分摊出的单元（区间为分摊值，非真实语音边界）。</summary>
    SplitShare,
}
