using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Stub;

namespace VoiceTranslator.Core.Tests;

public sealed class SegmentPipelineTests
{
    private static Segment NewSegment() =>
        new("s-000001", Language.Zh, TimeSpan.Zero, TimeSpan.FromMilliseconds(50));

    /// <summary>每次取时钟前进 100ms，用于验证打点单调推进（真实时钟由 Desktop 注入）。</summary>
    private static SegmentPipeline NewPipeline(
        ISpeechRecognizer? recognizer = null,
        ITranslator? translator = null,
        ISpeechSynthesizer? synthesizer = null,
        SegmentTimeouts? timeouts = null)
    {
        var tick = TimeSpan.Zero;
        return new SegmentPipeline(
            recognizer ?? new StubSpeechRecognizer("今天天气很好。"),
            translator ?? new StubTranslator("The weather is nice today."),
            synthesizer ?? new StubSpeechSynthesizer(frameCount: 3),
            timeouts,
            () => tick += TimeSpan.FromMilliseconds(100));
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> AudioAsync(int frames = 2)
    {
        for (var index = 0; index < frames; index++)
        {
            await Task.Yield();
            yield return new byte[3200];
        }
    }

    [Fact]
    public async Task Success_Runs_All_Stages_And_Delivers_Every_Frame()
    {
        var pipeline = NewPipeline();
        var segment = NewSegment();
        var played = new List<int>();

        var result = await pipeline.ProcessAsync(
            segment,
            AudioAsync(),
            (frame, _) =>
            {
                played.Add(frame.Length);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(SegmentState.Completed, result.State);
        Assert.Equal("今天天气很好。", result.SourceText);
        Assert.Equal("The weather is nice today.", result.TranslatedText);
        Assert.Equal(new[] { 3200, 3200, 3200 }, played);
        Assert.NotNull(result.RecognitionCompletedAt);
        Assert.NotNull(result.TranslationCompletedAt);
        Assert.NotNull(result.SynthesisFirstFrameAt);
        Assert.NotNull(result.FirstPlaybackFrameSubmittedAt);
        Assert.NotNull(result.EndedAt);
        Assert.Equal(result.FirstPlaybackFrameSubmittedAt - result.PcmEnd, result.Latency);
        Assert.True(result.Latency > TimeSpan.Zero);
        Assert.Null(result.DropReason);
    }

    [Fact]
    public async Task Empty_Recognition_Text_Drops_Without_Translation()
    {
        var translator = new StubTranslator("不应被调用");
        var synthesizer = new StubSpeechSynthesizer();
        var pipeline = NewPipeline(new StubSpeechRecognizer(string.Empty), translator, synthesizer);

        var result = await pipeline.ProcessAsync(
            NewSegment(),
            AudioAsync(),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.Equal(SegmentState.Dropped, result.State);
        Assert.Equal(SegmentDropReason.EmptyText, result.DropReason);
        Assert.Equal(0, translator.CallCount);
        Assert.Null(synthesizer.LastText);
        Assert.Null(result.TranslatedText);
    }

    [Fact]
    public async Task Recognition_Failure_Drops_Segment_With_Detail()
    {
        var pipeline = NewPipeline(new StubSpeechRecognizer("今天天气很好。") { FailOnFinish = true });

        var result = await pipeline.ProcessAsync(
            NewSegment(),
            AudioAsync(),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.Equal(SegmentState.Dropped, result.State);
        Assert.Equal(SegmentDropReason.RecognitionFailed, result.DropReason);
        Assert.Contains("替身注入", result.DropDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recognition_Finalize_Timeout_Drops_Segment()
    {
        var pipeline = NewPipeline(
            new StubSpeechRecognizer("今天天气很好。") { FinishDelay = TimeSpan.FromSeconds(30) },
            timeouts: new SegmentTimeouts(
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromMilliseconds(50)));

        var result = await pipeline.ProcessAsync(
            NewSegment(),
            AudioAsync(),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.Equal(SegmentState.Dropped, result.State);
        Assert.Equal(SegmentDropReason.RecognitionFailed, result.DropReason);
        Assert.Contains("超时", result.DropDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Translation_Failure_Drops_Segment_Without_Synthesis()
    {
        var synthesizer = new StubSpeechSynthesizer();
        var pipeline = NewPipeline(translator: new StubTranslator("不应被调用") { Fail = true }, synthesizer: synthesizer);

        var result = await pipeline.ProcessAsync(
            NewSegment(),
            AudioAsync(),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.Equal(SegmentState.Dropped, result.State);
        Assert.Equal(SegmentDropReason.TranslationFailed, result.DropReason);
        Assert.Null(synthesizer.LastText);
    }

    [Fact]
    public async Task Synthesis_First_Frame_Timeout_Drops_Segment()
    {
        var pipeline = NewPipeline(
            synthesizer: new StubSpeechSynthesizer(frameCount: 1) { FrameDelay = TimeSpan.FromSeconds(30) },
            timeouts: new SegmentTimeouts(
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromMilliseconds(50)));

        var result = await pipeline.ProcessAsync(
            NewSegment(),
            AudioAsync(),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.Equal(SegmentState.Dropped, result.State);
        Assert.Equal(SegmentDropReason.SynthesisFailed, result.DropReason);
    }

    [Fact]
    public async Task Caller_Cancellation_Stops_Segment_And_Propagates()
    {
        var pipeline = NewPipeline();
        var segment = NewSegment();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pipeline.ProcessAsync(segment, AudioAsync(), (_, _) => ValueTask.CompletedTask, cancellation.Token));

        Assert.Equal(SegmentState.Dropped, segment.State);
        Assert.Equal(SegmentDropReason.SessionStopped, segment.DropReason);
    }
}
