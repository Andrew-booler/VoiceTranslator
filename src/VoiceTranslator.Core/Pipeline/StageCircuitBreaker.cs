namespace VoiceTranslator.Core.Pipeline;

/// <summary>管线的三个阶段，用于按阶段统计连续失败（docs/翻译流水线设计.md §5.2）。</summary>
public enum PipelineStage
{
    Recognition,
    Translation,
    Synthesis,
}

public static class PipelineStageExtensions
{
    public static string ToDisplayName(this PipelineStage stage) => stage switch
    {
        PipelineStage.Recognition => "识别",
        PipelineStage.Translation => "翻译",
        PipelineStage.Synthesis => "合成",
        _ => stage.ToString(),
    };
}

/// <summary>
/// 熔断参数：同一阶段连续失败达到 <paramref name="FailureThreshold"/> 段即暂停该阶段
/// <paramref name="PauseDuration"/>，期间进入该阶段的段直接丢弃，恢复后只处理新段（D-02）。
/// 默认值是设计口径（docs/翻译流水线设计.md §5.2），尚未用真实错误码分布校准。
/// </summary>
public sealed record StageCircuitOptions
{
    public const int DefaultFailureThreshold = 5;

    public static TimeSpan DefaultPauseDuration => TimeSpan.FromSeconds(30);

    public static StageCircuitOptions Default { get; } = new();

    /// <summary>同一阶段连续失败多少段触发暂停。</summary>
    public int FailureThreshold { get; init; } = DefaultFailureThreshold;

    /// <summary>触发后暂停多久。</summary>
    public TimeSpan PauseDuration { get; init; } = DefaultPauseDuration;
}

/// <summary>
/// 阶段级熔断器（docs/翻译流水线设计.md §5.2、FR-507）：按阶段维护「连续失败段数」与暂停截止时刻。
/// 连续失败按**阶段完成顺序**计：并发阶段（翻译、合成）哪个先完成失败，就记在哪个阶段上，不做重排。
/// 只有调用方明确告知阶段失败时才计数；会话取消、积压丢弃、回声抑制等与阶段健康无关的终态不参与。
/// </summary>
public sealed class StageCircuitBreaker
{
    private static readonly int StageCount = Enum.GetValues<PipelineStage>().Length;

    private readonly object _sync = new();
    private readonly int[] _consecutiveFailures = new int[StageCount];
    private readonly TimeSpan?[] _pausedUntil = new TimeSpan?[StageCount];
    private readonly StageCircuitOptions _options;

    private int _trips;

    public StageCircuitBreaker(StageCircuitOptions? options = null)
    {
        _options = options ?? StageCircuitOptions.Default;
        if (_options.FailureThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.FailureThreshold, "连续失败阈值必须大于 0。");
        }

        if (_options.PauseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.PauseDuration, "暂停时长必须大于 0。");
        }
    }

    /// <summary>本会话累计触发次数（FR-507 的界面提示口径）。</summary>
    public int Trips => Volatile.Read(ref _trips);

    /// <summary>当前连续失败段数（测试与诊断用）。</summary>
    public int ConsecutiveFailures(PipelineStage stage)
    {
        lock (_sync)
        {
            return _consecutiveFailures[(int)stage];
        }
    }

    /// <summary>
    /// 该阶段是否处于暂停期。跨过暂停截止时刻后自动恢复并清零连续失败计数：
    /// 恢复后只处理新段，不补历史段（D-02）。
    /// </summary>
    public bool IsPaused(PipelineStage stage, TimeSpan now, out TimeSpan remaining)
    {
        lock (_sync)
        {
            var index = (int)stage;
            if (_pausedUntil[index] is not { } pausedUntil)
            {
                remaining = TimeSpan.Zero;
                return false;
            }

            if (now < pausedUntil)
            {
                remaining = pausedUntil - now;
                return true;
            }

            _pausedUntil[index] = null;
            _consecutiveFailures[index] = 0;
            remaining = TimeSpan.Zero;
            return false;
        }
    }

    /// <summary>该阶段成功一段：连续失败清零。</summary>
    public void RecordSuccess(PipelineStage stage)
    {
        lock (_sync)
        {
            _consecutiveFailures[(int)stage] = 0;
        }
    }

    /// <summary>
    /// 该阶段失败一段。达到阈值时进入暂停并返回 true；暂停期内的失败不再重复计数，
    /// 避免暂停结束后因旧失败直接二次触发。
    /// </summary>
    public bool RecordFailure(PipelineStage stage, TimeSpan now)
    {
        lock (_sync)
        {
            var index = (int)stage;
            if (_pausedUntil[index] is not null)
            {
                return false;
            }

            if (++_consecutiveFailures[index] < _options.FailureThreshold)
            {
                return false;
            }

            _consecutiveFailures[index] = 0;
            _pausedUntil[index] = now + _options.PauseDuration;
            Interlocked.Increment(ref _trips);
            return true;
        }
    }
}
