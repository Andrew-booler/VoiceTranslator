using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

/// <summary>docs/翻译流水线设计.md §5.2 的阶段熔断口径：连续失败计数、暂停期、恢复与成功清零。</summary>
public sealed class StageCircuitBreakerTests
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private static StageCircuitBreaker NewBreaker(int threshold = 3, TimeSpan? pause = null) =>
        new(new StageCircuitOptions { FailureThreshold = threshold, PauseDuration = pause ?? Pause });

    [Fact]
    public void Default_Options_Match_Design()
    {
        Assert.Equal(5, StageCircuitOptions.DefaultFailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), StageCircuitOptions.Default.PauseDuration);
        Assert.Equal(5, StageCircuitOptions.Default.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), StageCircuitOptions.Default.PauseDuration);
    }

    [Fact]
    public void Failures_Below_Threshold_Do_Not_Pause()
    {
        var breaker = NewBreaker(threshold: 3);

        Assert.False(breaker.RecordFailure(PipelineStage.Translation, TimeSpan.Zero));
        Assert.False(breaker.RecordFailure(PipelineStage.Translation, TimeSpan.Zero));

        Assert.Equal(2, breaker.ConsecutiveFailures(PipelineStage.Translation));
        Assert.Equal(0, breaker.Trips);
        Assert.False(breaker.IsPaused(PipelineStage.Translation, TimeSpan.Zero, out _));
    }

    [Fact]
    public void Reaching_Threshold_Pauses_Stage_For_Configured_Duration()
    {
        var breaker = NewBreaker(threshold: 2);

        breaker.RecordFailure(PipelineStage.Translation, TimeSpan.FromSeconds(1));
        Assert.True(breaker.RecordFailure(PipelineStage.Translation, TimeSpan.FromSeconds(2)));

        Assert.Equal(1, breaker.Trips);
        Assert.True(breaker.IsPaused(PipelineStage.Translation, TimeSpan.FromSeconds(2), out var remaining));
        Assert.Equal(Pause, remaining);
        Assert.True(breaker.IsPaused(PipelineStage.Translation, TimeSpan.FromSeconds(31), out remaining));
        Assert.Equal(TimeSpan.FromSeconds(1), remaining);
    }

    [Fact]
    public void Pause_Expires_And_Resets_Consecutive_Count()
    {
        var breaker = NewBreaker(threshold: 2, pause: TimeSpan.FromMilliseconds(500));
        Assert.False(breaker.RecordFailure(PipelineStage.Synthesis, TimeSpan.Zero));
        Assert.True(breaker.RecordFailure(PipelineStage.Synthesis, TimeSpan.Zero));

        Assert.False(breaker.IsPaused(PipelineStage.Synthesis, TimeSpan.FromMilliseconds(500), out var remaining));
        Assert.Equal(TimeSpan.Zero, remaining);
        Assert.Equal(0, breaker.ConsecutiveFailures(PipelineStage.Synthesis));

        // 恢复后重新从 0 计数：再失败 1 段距阈值仍差 1，不二次触发。
        Assert.False(breaker.RecordFailure(PipelineStage.Synthesis, TimeSpan.FromMilliseconds(600)));
        Assert.Equal(1, breaker.ConsecutiveFailures(PipelineStage.Synthesis));
        Assert.Equal(1, breaker.Trips);
    }

    [Fact]
    public void Success_Resets_Consecutive_Failures()
    {
        var breaker = NewBreaker(threshold: 3);

        breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero);
        breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero);
        breaker.RecordSuccess(PipelineStage.Recognition);
        Assert.Equal(0, breaker.ConsecutiveFailures(PipelineStage.Recognition));

        breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero);
        breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero);
        Assert.Equal(0, breaker.Trips);
        Assert.False(breaker.IsPaused(PipelineStage.Recognition, TimeSpan.Zero, out _));
    }

    [Fact]
    public void Stages_Are_Counted_Independently()
    {
        var breaker = NewBreaker(threshold: 2);

        breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero);
        Assert.True(breaker.RecordFailure(PipelineStage.Recognition, TimeSpan.Zero));

        Assert.True(breaker.IsPaused(PipelineStage.Recognition, TimeSpan.Zero, out _));
        Assert.False(breaker.IsPaused(PipelineStage.Translation, TimeSpan.Zero, out _));
        Assert.False(breaker.IsPaused(PipelineStage.Synthesis, TimeSpan.Zero, out _));
        Assert.Equal(1, breaker.Trips);
    }

    [Fact]
    public void Failures_During_Pause_Do_Not_Trip_Again()
    {
        var breaker = NewBreaker(threshold: 1, pause: TimeSpan.FromSeconds(10));
        Assert.True(breaker.RecordFailure(PipelineStage.Translation, TimeSpan.Zero));

        Assert.False(breaker.RecordFailure(PipelineStage.Translation, TimeSpan.FromSeconds(1)));
        Assert.Equal(1, breaker.Trips);
        Assert.True(breaker.IsPaused(PipelineStage.Translation, TimeSpan.FromSeconds(9), out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(1), remaining);
    }

    [Fact]
    public void Invalid_Options_Are_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBreaker(threshold: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBreaker(threshold: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBreaker(pause: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBreaker(pause: TimeSpan.FromSeconds(-1)));
    }
}
