using System.Collections.Concurrent;
using System.Threading.Channels;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// 提前送翻：识别协调器的单元产出、10s 音频级强制截断、停止尾段，以及调度器「已识别单元」提交路径。
/// 全部使用替身，不联网、不依赖音频设备（NFR-09）。
/// </summary>
public sealed class EarlyCommitCoordinatorTests
{
    private const int FrameBytes = 640;

    /// <summary>20ms 一帧：640 字节 / 32 字节每毫秒。</summary>
    private static byte[] Frame() => new byte[FrameBytes];

    [Fact]
    public async Task Sentence_End_Produces_Unit_With_Backed_Off_Audio_End()
    {
        var recognized = new ConcurrentQueue<RecognizedUtterance>();
        var recognizer = new FakeStreamingRecognizer();
        await using var coordinator = NewCoordinator(recognizer, recognized, maxUtterance: TimeSpan.FromSeconds(10));

        _ = coordinator.RunAsync(CancellationToken.None);
        var session = await recognizer.WaitForSessionAsync();

        for (var index = 0; index < 50; index++)
        {
            coordinator.Accept(Frame());
        }

        await WaitUntilAsync(() => session.ReceivedCount >= 50);

        session.Emit("今天天气很好。", 1);
        await WaitUntilAsync(() => recognized.Count == 1);

        Assert.True(recognized.TryDequeue(out var first));
        Assert.Equal("今天天气很好。", first.Text);
        Assert.False(first.Forced);
        // 音频 1000ms，断句静音阈值 400ms：源语音结束估计在 600ms。
        Assert.InRange(first.PcmStart.TotalMilliseconds, 0, 1);
        Assert.InRange(first.PcmEnd.TotalMilliseconds, 590, 620);

        session.Emit("我们下午去公园。", 2);
        await WaitUntilAsync(() => recognized.Count == 1);
        Assert.True(recognized.TryDequeue(out var second));
        // 单元区间连续：第二个单元从第一个单元的终点开始。
        Assert.Equal(first.PcmEnd, second.PcmStart);
        Assert.True(second.PcmEnd > second.PcmStart);
        Assert.Equal(0, coordinator.ForcedTruncations);
    }

    [Fact]
    public async Task Audio_Cap_Finishes_Task_And_Restarts_On_Same_Recognizer()
    {
        var recognized = new ConcurrentQueue<RecognizedUtterance>();
        var recognizer = new FakeStreamingRecognizer { TailText = "这是尾段。" };
        await using var coordinator = NewCoordinator(recognizer, recognized, maxUtterance: TimeSpan.FromSeconds(1));

        _ = coordinator.RunAsync(CancellationToken.None);
        var first = await recognizer.WaitForSessionAsync();

        for (var index = 0; index < 60; index++)
        {
            coordinator.Accept(Frame());
        }

        await WaitUntilAsync(() => recognized.Count == 1);

        Assert.True(recognized.TryDequeue(out var unit));
        Assert.Equal("这是尾段。", unit.Text);
        Assert.True(unit.Forced);
        Assert.Equal(1, first.FinishCalls);
        // 强制截断落在音频上：终点就是截断点（不做静音阈值回推），不早于 1s 上限。
        Assert.InRange(unit.PcmEnd.TotalMilliseconds, 1000, 1300);
        Assert.Equal(1, coordinator.ForcedTruncations);

        // 截断后在同一识别器上重开任务继续识别。
        var second = await recognizer.WaitForSessionAsync(2);
        Assert.NotSame(first, second);
        Assert.Equal(2, recognizer.SessionCount);
    }

    [Fact]
    public async Task Stop_Finishes_Task_And_Commits_Tail_Unit()
    {
        var recognized = new ConcurrentQueue<RecognizedUtterance>();
        var recognizer = new FakeStreamingRecognizer { TailText = "没收尾的一句" };
        await using var coordinator = NewCoordinator(recognizer, recognized, maxUtterance: TimeSpan.FromSeconds(10));

        _ = coordinator.RunAsync(CancellationToken.None);
        var session = await recognizer.WaitForSessionAsync();

        for (var index = 0; index < 10; index++)
        {
            coordinator.Accept(Frame());
        }

        await WaitUntilAsync(() => session.ReceivedCount >= 10);
        await coordinator.StopAsync();

        Assert.True(recognized.TryDequeue(out var tail));
        Assert.Equal("没收尾的一句", tail.Text);
        Assert.True(tail.Forced);
        Assert.Equal(1, session.FinishCalls);
        Assert.Equal(1, recognizer.SessionCount);
    }

    [Fact]
    public async Task Non_Translatable_Unit_Is_Not_Committed()
    {
        var recognized = new ConcurrentQueue<RecognizedUtterance>();
        var recognizer = new FakeStreamingRecognizer();
        await using var coordinator = NewCoordinator(recognizer, recognized, maxUtterance: TimeSpan.FromSeconds(10));

        _ = coordinator.RunAsync(CancellationToken.None);
        var session = await recognizer.WaitForSessionAsync();

        coordinator.Accept(Frame());
        await WaitUntilAsync(() => session.ReceivedCount >= 1);

        session.Emit("。", 1);
        session.Emit("……", 2);
        await Task.Delay(100);

        Assert.Empty(recognized);
        Assert.Equal(0, coordinator.Units);
    }

    [Fact]
    public async Task SubmitRecognized_Starts_From_Translation_Without_Recognition()
    {
        var queue = new PlaybackQueue(maxPendingAudioMs: 5_000, maxPendingSegments: 4);
        var recognizer = new ThrowingRecognizer();
        await using var scheduler = new SegmentScheduler(
            recognizer,
            new EchoTranslator(),
            Array.Empty<ISpeechSynthesizer>(),
            queue,
            speakTranslation: false);

        var segment = new Segment(
            "u-000001",
            Language.Zh,
            TimeSpan.FromMilliseconds(1000),
            TimeSpan.FromMilliseconds(2600),
            TimeSpan.FromMilliseconds(2700),
            forcedTruncation: true);

        scheduler.SubmitRecognized(segment, "今天天气很好。");
        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.Equal("今天天气很好。", segment.SourceText);
        Assert.Equal("T今天天气很好。", segment.TranslatedText);
        Assert.NotNull(segment.RecognitionStartedAt);
        Assert.NotNull(segment.RecognitionCompletedAt);
        Assert.Equal(TimeSpan.FromMilliseconds(2700), segment.CommitTriggeredAt);
        Assert.True(segment.ForcedTruncation);
        // 识别阶段被完全跳过：替身识别器一次都没被调用。
        Assert.Equal(0, recognizer.Calls);
    }

    [Fact]
    public void Segment_Requires_End_After_Start_For_Commit_Units()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Segment(
            "u-000002",
            Language.Zh,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMilliseconds(500)));
    }

    private static EarlyCommitCoordinator NewCoordinator(
        FakeStreamingRecognizer recognizer,
        ConcurrentQueue<RecognizedUtterance> recognized,
        TimeSpan maxUtterance) =>
        new(
            recognizer,
            new EarlyCommitOptions
            {
                MaxSentenceSilenceMs = 400,
                MaxUtterance = maxUtterance,
                StopGrace = TimeSpan.FromSeconds(2),
            },
            recognized.Enqueue);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("等待条件超时。");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>流式识别替身：每个任务一个会话，会话收到的音频可读、单元由用例显式注入。</summary>
    private sealed class FakeStreamingRecognizer : IStreamingSpeechRecognizer
    {
        private readonly object _gate = new();
        private readonly List<FakeSession> _sessions = [];
        private int _count;

        public string TailText { get; init; } = string.Empty;

        public int SessionCount => Volatile.Read(ref _count);

        public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("提前送翻路径不使用逐段识别会话。");

        public Task<IStreamingRecognitionSession> StartStreamingSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = new FakeSession(TailText);
            lock (_gate)
            {
                _sessions.Add(session);
            }

            Interlocked.Increment(ref _count);
            return Task.FromResult<IStreamingRecognitionSession>(session);
        }

        public async Task<FakeSession> WaitForSessionAsync(int index = 1)
        {
            await WaitUntilAsync(() => SessionCount >= index);
            lock (_gate)
            {
                return _sessions[index - 1];
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSession(string tailText) : IStreamingRecognitionSession
    {
        private readonly Channel<RecognitionUnit> _units = Channel.CreateUnbounded<RecognitionUnit>();
        private int _received;
        private int _finishCalls;

        public int ReceivedCount => Volatile.Read(ref _received);

        public int FinishCalls => Volatile.Read(ref _finishCalls);

        public Exception? Failure => null;

        public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _received);
            return ValueTask.CompletedTask;
        }

        public async Task<RecognitionUnit?> WaitForUnitAsync(CancellationToken cancellationToken)
        {
            while (await _units.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_units.Reader.TryRead(out var unit))
                {
                    return unit;
                }
            }

            return null;
        }

        public Task<string> FinishAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _finishCalls);
            _units.Writer.TryComplete();
            return Task.FromResult(tailText);
        }

        public ValueTask DisposeAsync()
        {
            _units.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public void Emit(string text, int sentenceId) => _units.Writer.TryWrite(new RecognitionUnit(text, sentenceId));
    }

    private sealed class ThrowingRecognizer : ISpeechRecognizer
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("已识别单元的提交不应再进入识别阶段。");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EchoTranslator : ITranslator
    {
        public Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken) => Task.FromResult($"T{sourceText}");
    }
}
