namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 按注册顺序依次询问各策略，命中即返回（D-17 的方案池）：先问最便宜的「播放时间窗」，
/// 未命中再问「文本相似度」兜底；后续 AEC 与虚拟声卡隔离按同一顺序追加即可。
/// 播放登记会转发给全部策略，各策略自行维护窗口与已播文本。
/// </summary>
public sealed class EchoSuppressorChain : IEchoSuppressor
{
    private readonly IReadOnlyList<IEchoSuppressor> _suppressors;

    /// <param name="suppressors">按询问顺序排列的策略；注册顺序即优先级。</param>
    public EchoSuppressorChain(IEnumerable<IEchoSuppressor> suppressors)
    {
        ArgumentNullException.ThrowIfNull(suppressors);
        _suppressors = suppressors.ToArray();
    }

    /// <inheritdoc />
    public void RegisterPlayback(PlaybackRecord playback)
    {
        foreach (var suppressor in _suppressors)
        {
            suppressor.RegisterPlayback(playback);
        }
    }

    /// <inheritdoc />
    public EchoDecision Evaluate(string sourceText, TimeSpan capturedAt)
    {
        foreach (var suppressor in _suppressors)
        {
            var decision = suppressor.Evaluate(sourceText, capturedAt);
            if (decision.IsEcho)
            {
                return decision;
            }
        }

        return EchoDecision.Accept;
    }
}
