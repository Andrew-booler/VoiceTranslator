using System.Diagnostics;
using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Tests;

public sealed class SegmentSchedulerTests
{
    private const int FrameBytes = PlaybackQueue.DefaultFrameBytes;

    private static Segment NewSegment(int index) =>
        new($"s-{index:D6}", Language.Zh, TimeSpan.Zero, TimeSpan.FromMilliseconds(10));

    /// <summary>段音频：首字节写入段号，替身识别器据此产出「S{段号}」。</summary>
    private static byte[] Audio(int index, int frames = 1)
    {
        var pcm = new byte[frames * FrameBytes];
        pcm[0] = (byte)index;
        return pcm;
    }

    private static PlaybackQueue GenerousQueue() => new(maxPendingAudioMs: 60_000, maxPendingSegments: 16);

    private static SegmentScheduler NewScheduler(
        ISpeechRecognizer recognizer,
        ITranslator translator,
        IReadOnlyList<ISpeechSynthesizer> synthesizers,
        PlaybackQueue queue) => new(recognizer, translator, synthesizers, queue);

    [Fact]
    public async Task Silent_Mode_Skips_Synthesis_And_Completes_Without_Playback()
    {
        // FR-407 不播报：翻译完成即 Completed，不创建/调用合成客户端，也不进播放队列。
        var queue = GenerousQueue();
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            Array.Empty<ISpeechSynthesizer>(),
            queue,
            speakTranslation: false);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));
        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.NotNull(segment.TranslatedText);
        Assert.Null(segment.Latency);
        Assert.Null(segment.SynthesisStartedAt);
        Assert.Equal(0, scheduler.MaxSynthesisConcurrency);
        Assert.False(queue.TryReadFrame(new byte[FrameBytes], out _));
    }

    [Fact]
    public void Speaking_Mode_Requires_A_Synthesizer()
    {
        Assert.Throws<ArgumentException>(() => new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 1),
            new ProbeTranslator(1, null),
            Array.Empty<ISpeechSynthesizer>(),
            GenerousQueue()));
    }

    [Fact]
    public async Task Cross_Segment_Stages_Overlap_While_Recognition_Stays_Serial()
    {
        var recognizer = new ProbeRecognizer(finishDelayMs: 60);
        var translator = new ProbeTranslator(delayMs: 100, failFor: null);
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(
            recognizer,
            translator,
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 5) },
            queue);

        var segments = Enumerable.Range(1, 3).Select(NewSegment).ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            scheduler.Submit(segments[index], Audio(index + 1));
        }

        await PlayToEndAsync(scheduler, queue);

        Assert.All(segments, segment => Assert.Equal(SegmentState.Completed, segment.State));
        Assert.Equal(1, recognizer.MaxConcurrent);
        Assert.Equal(2, translator.MaxConcurrent);
        Assert.Equal(2, scheduler.MaxTranslationConcurrency);

        // 段 2 的识别在段 1 合成开始之前就已经在跑：跨段流水成立。
        Assert.True(
            segments[1].RecognitionStartedAt < segments[0].SynthesisStartedAt,
            $"段 2 识别 {segments[1].RecognitionStartedAt} 应早于段 1 合成 {segments[0].SynthesisStartedAt}。");
    }

    [Fact]
    public async Task Translation_Concurrency_Is_Capped_At_Two()
    {
        var translator = new ProbeTranslator(delayMs: 80, failFor: null);
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            translator,
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 1, frameDelayMs: 1) },
            queue);

        var segments = Enumerable.Range(1, 5).Select(NewSegment).ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            scheduler.Submit(segments[index], Audio(index + 1));
        }

        await PlayToEndAsync(scheduler, queue);

        Assert.All(segments, segment => Assert.Equal(SegmentState.Completed, segment.State));
        Assert.True(translator.MaxConcurrent <= SegmentScheduler.DefaultTranslationConcurrency);
        Assert.True(translator.MaxConcurrent >= 2, $"翻译未出现并行（最大并发 {translator.MaxConcurrent}）。");
    }

    [Fact]
    public async Task Synthesis_Concurrency_Follows_Client_Pool()
    {
        var clients = new[]
        {
            new ProbeSynthesizer(_ => 4, frameDelayMs: 20),
            new ProbeSynthesizer(_ => 4, frameDelayMs: 20),
        };
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(new ProbeRecognizer(finishDelayMs: 5), new ProbeTranslator(5, null), clients, queue);

        var segments = Enumerable.Range(1, 4).Select(NewSegment).ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            scheduler.Submit(segments[index], Audio(index + 1));
        }

        await PlayToEndAsync(scheduler, queue);

        Assert.All(segments, segment => Assert.Equal(SegmentState.Completed, segment.State));
        Assert.Equal(2, scheduler.MaxSynthesisConcurrency);
        Assert.All(clients, client => Assert.Equal(1, client.MaxConcurrent));
    }

    [Fact]
    public async Task Playback_Order_Follows_Submission_Even_If_Later_Segment_Is_Ready_First()
    {
        // 段 1 合成慢、段 2 合成快：段 2 的首帧先产出，但播放必须先出段 1。
        var synthesizer = new ProbeSynthesizer(text => text == "T1" ? 6 : 1, frameDelayMs: 10);
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(new ProbeRecognizer(finishDelayMs: 5), new ProbeTranslator(5, null), new[] { synthesizer }, queue);

        var first = NewSegment(1);
        var second = NewSegment(2);
        scheduler.Submit(first, Audio(1));
        scheduler.Submit(second, Audio(2));

        var log = await PlayToEndAsync(scheduler, queue);

        Assert.Equal(new[] { "s-000001", "s-000002" }, log.Order.Distinct().ToArray());
        Assert.True(log.Order.Count(id => id == "s-000001") >= 6, "段 1 的 6 帧应全部排在段 2 之前。");
        Assert.Equal("s-000002", log.Order[^1]);
        Assert.All(new[] { first, second }, segment => Assert.Equal(SegmentState.Completed, segment.State));
    }

    [Fact]
    public async Task Backlog_Drops_Oldest_Unstarted_Segments_And_Keeps_Playing_One()
    {
        // 播放远慢于合成：段 2、段 3 在段 1 还在播时就已经排在队列里，构成积压。
        var queue = new PlaybackQueue(maxPendingAudioMs: 60_000, maxPendingSegments: 2);
        var synthesizer = new ProbeSynthesizer(_ => 10, frameDelayMs: 0);
        await using var scheduler = NewScheduler(new ProbeRecognizer(finishDelayMs: 5), new ProbeTranslator(5, null), new[] { synthesizer }, queue);

        var first = NewSegment(1);
        scheduler.Submit(first, Audio(1));
        var firstFrame = await WaitForFirstFrameAsync(queue);
        Assert.True(firstFrame.IsSegmentFirst);
        Assert.True(scheduler.NotifySegmentPlaying(firstFrame.SegmentId));

        var second = NewSegment(2);
        var third = NewSegment(3);
        var fourth = NewSegment(4);
        scheduler.Submit(second, Audio(2));
        scheduler.Submit(third, Audio(3));
        scheduler.Submit(fourth, Audio(4));

        var log = await PlayToEndAsync(scheduler, queue, delayPerFrameMs: 50);

        Assert.Equal(SegmentState.Completed, first.State);
        Assert.Equal(SegmentState.Dropped, second.State);
        Assert.Equal(SegmentDropReason.PlaybackBacklog, second.DropReason);
        Assert.Equal(SegmentState.Dropped, third.State);
        Assert.Equal(SegmentDropReason.PlaybackBacklog, third.DropReason);
        Assert.Equal(SegmentState.Completed, fourth.State);
        Assert.Equal(2, scheduler.BacklogDrops);
        Assert.Equal(new[] { "s-000001", "s-000004" }, log.Order.Distinct().ToArray());
    }

    [Fact]
    public async Task Segment_Failure_Does_Not_Block_Later_Segments()
    {
        var translator = new ProbeTranslator(delayMs: 5, failFor: text => text == "S2");
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            translator,
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue);

        var segments = Enumerable.Range(1, 3).Select(NewSegment).ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            scheduler.Submit(segments[index], Audio(index + 1));
        }

        var log = await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, segments[0].State);
        Assert.Equal(SegmentState.Dropped, segments[1].State);
        Assert.Equal(SegmentDropReason.TranslationFailed, segments[1].DropReason);
        Assert.Equal(SegmentState.Completed, segments[2].State);
        Assert.Equal(new[] { "s-000001", "s-000003" }, log.Order.Distinct().ToArray());
        Assert.Equal(0, scheduler.BacklogDrops);
    }

    [Fact]
    public async Task Underruns_Are_Counted_When_Synthesis_Is_Slower_Than_Playback()
    {
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 40) },
            queue);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));

        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.True(queue.Underruns > 0, "合成慢于播放时应出现欠载补静音。");
    }

    [Fact]
    public async Task Played_Segment_Completes_With_Latency_And_Text()
    {
        var queue = GenerousQueue();
        await using var scheduler = NewScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));
        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.Equal("S1", segment.SourceText);
        Assert.Equal("T1", segment.TranslatedText);
        Assert.NotNull(segment.SynthesisFirstFrameAt);
        Assert.NotNull(segment.FirstPlaybackFrameSubmittedAt);
        Assert.NotNull(segment.EndedAt);
        Assert.NotNull(segment.Latency);
        Assert.True(segment.Latency > TimeSpan.Zero);
        Assert.Equal(0, scheduler.PendingCount);
    }

    [Fact]
    public async Task Echo_Hit_Drops_Segment_Before_Translation_And_Counts_By_Strategy()
    {
        var translator = new ProbeTranslator(5, null);
        var queue = GenerousQueue();
        var spy = new SpyEchoSuppressor(text =>
            text == "S2" ? EchoDecision.Suppressed(EchoSuppressionStrategy.TextSimilarity) : EchoDecision.Accept);
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            translator,
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue,
            echoSuppressor: spy);

        var first = NewSegment(1);
        var second = NewSegment(2);
        scheduler.Submit(first, Audio(1));
        scheduler.Submit(second, Audio(2));

        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, first.State);
        Assert.Equal(SegmentState.Dropped, second.State);
        Assert.Equal(SegmentDropReason.EchoSuppressed, second.DropReason);
        Assert.Contains("文本相似度", second.DropDetail);

        // 判定必须发生在投递翻译之前：命中段没有任何翻译副作用。
        Assert.Null(second.TranslationStartedAt);
        Assert.Null(second.SynthesisStartedAt);
        Assert.Null(second.TranslatedText);

        // 判定输入用原文 + PcmEnd（采集结束时刻），与播放登记同一时钟。
        Assert.Contains(("S2", second.PcmEnd), spy.Evaluations);

        Assert.Equal(1, scheduler.EchoSuppressedCount);
        Assert.Equal(1, scheduler.EchoSuppressedByStrategy[EchoSuppressionStrategy.TextSimilarity]);
        Assert.False(scheduler.EchoSuppressedByStrategy.ContainsKey(EchoSuppressionStrategy.PlaybackWindow));
    }

    [Fact]
    public async Task Accepted_Segment_Evaluates_With_PcmEnd_And_Plays_To_Completion()
    {
        var queue = GenerousQueue();
        var spy = new SpyEchoSuppressor(_ => EchoDecision.Accept);
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue,
            echoSuppressor: spy);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));

        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, segment.State);
        Assert.Contains(("S1", segment.PcmEnd), spy.Evaluations);
        Assert.Equal(0, scheduler.EchoSuppressedCount);
    }

    [Fact]
    public async Task Playback_Record_Uses_Actual_Dequeue_Times_And_Segment_Texts()
    {
        var queue = GenerousQueue();
        var spy = new SpyEchoSuppressor(_ => EchoDecision.Accept);
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 4, frameDelayMs: 1) },
            queue,
            echoSuppressor: spy);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));

        // 合成早已完成，但播放侧晚 150ms 才出队：播放区间的起点必须是出队时刻，不是合成首帧时刻。
        await WaitUntilAsync(() => queue.PendingSegments > 0);
        await Task.Delay(150);

        var firstFrame = await WaitForFirstFrameAsync(queue);
        Assert.True(scheduler.NotifySegmentPlaying(firstFrame.SegmentId));

        await PlayToEndAsync(scheduler, queue);

        var record = spy.Recordings[^1];
        Assert.Equal(segment.FirstPlaybackFrameSubmittedAt, record.StartAt);
        Assert.Equal(segment.EndedAt, record.EndAt);
        Assert.True(record.EndAt > record.StartAt);
        Assert.Equal("S1", record.SourceText);
        Assert.Equal("T1", record.TranslatedText);
        Assert.True(
            record.StartAt - segment.SynthesisFirstFrameAt >= TimeSpan.FromMilliseconds(100),
            $"播放起点 {record.StartAt} 应明显晚于合成首帧 {segment.SynthesisFirstFrameAt}。");

        // 首帧先登记一次「进行中的播放」，末帧再登记完整区间。
        Assert.True(spy.Recordings.Count >= 2, "应同时登记进行中的播放与完整播放区间。");
        Assert.All(spy.Recordings, item => Assert.Equal("T1", item.TranslatedText));
    }

    [Fact]
    public async Task Playback_Record_Uses_Audible_Times_When_Provided()
    {
        var queue = GenerousQueue();
        var spy = new SpyEchoSuppressor(_ => EchoDecision.Accept);
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 4, frameDelayMs: 1) },
            queue,
            echoSuppressor: spy);

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));

        var firstFrame = await WaitForFirstFrameAsync(queue);
        var audibleStart = scheduler.Now + TimeSpan.FromMilliseconds(120);
        Assert.True(scheduler.NotifySegmentPlaying(firstFrame.SegmentId, audibleStart));

        // SL 仍按写入设备的时刻打点，不被可听时刻污染。
        Assert.NotNull(segment.FirstPlaybackFrameSubmittedAt);
        Assert.True(segment.FirstPlaybackFrameSubmittedAt < audibleStart);
        Assert.Equal(audibleStart, spy.Recordings[^1].StartAt);

        var audibleEnd = audibleStart + TimeSpan.FromSeconds(1);
        Assert.True(scheduler.NotifySegmentPlayed(firstFrame.SegmentId, audibleEnd));

        var record = spy.Recordings[^1];
        Assert.Equal(audibleStart, record.StartAt);
        Assert.Equal(audibleEnd, record.EndAt);
        Assert.True(record.EndAt > segment.EndedAt, "播放区间终点应晚于写入设备的结束时刻（含输出延迟）。");
    }

    [Fact]
    public async Task Dispose_Drops_Pending_Segments_As_Session_Stopped()
    {
        var recognizer = new ProbeRecognizer(finishDelayMs: 5_000);
        var queue = GenerousQueue();
        var scheduler = NewScheduler(
            recognizer,
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 1, frameDelayMs: 1) },
            queue);

        var first = NewSegment(1);
        var second = NewSegment(2);
        scheduler.Submit(first, Audio(1));
        scheduler.Submit(second, Audio(2));
        await Task.Delay(50);

        await scheduler.DisposeAsync();

        Assert.Equal(SegmentState.Dropped, first.State);
        Assert.Equal(SegmentDropReason.SessionStopped, first.DropReason);
        Assert.Equal(SegmentState.Dropped, second.State);
        Assert.Equal(SegmentDropReason.SessionStopped, second.DropReason);
        Assert.Equal(0, scheduler.PendingCount);
    }

    [Fact]
    public async Task Circuit_Trips_On_Consecutive_Translation_Failures_And_Drops_Segments_During_Pause()
    {
        var clock = new ManualClock();
        var failing = new HashSet<string> { "S1", "S2" };
        var queue = GenerousQueue();
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, text => failing.Contains(text)),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue,
            clock: () => clock.Now,
            circuitOptions: new StageCircuitOptions
            {
                FailureThreshold = 2,
                PauseDuration = TimeSpan.FromMilliseconds(500),
            });

        for (var index = 1; index <= 2; index++)
        {
            var segment = NewSegment(index);
            scheduler.Submit(segment, Audio(index));
            await PlayToEndAsync(scheduler, queue);
            Assert.Equal(SegmentDropReason.TranslationFailed, segment.DropReason);
        }

        Assert.Equal(1, scheduler.CircuitBreakerTrips);
        Assert.True(scheduler.TryGetStagePause(PipelineStage.Translation, out var remaining));
        Assert.True(remaining > TimeSpan.Zero && remaining <= TimeSpan.FromMilliseconds(500));

        // 暂停期内的段直接以 StagePaused 丢弃，不进入翻译。
        var duringPause = NewSegment(3);
        scheduler.Submit(duringPause, Audio(3));
        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Dropped, duringPause.State);
        Assert.Equal(SegmentDropReason.StagePaused, duringPause.DropReason);
        Assert.Null(duringPause.TranslationStartedAt);
        Assert.Contains("翻译", duringPause.DropDetail);
        Assert.Contains("剩余", duringPause.DropDetail);
        Assert.Equal(1, scheduler.StagePausedDrops);

        // 暂停到期后恢复：新段正常走完，触发次数不再增加（D-02 不补历史段）。
        clock.Advance(TimeSpan.FromMilliseconds(500));
        failing.Clear();
        var resumed = NewSegment(4);
        scheduler.Submit(resumed, Audio(4));
        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentState.Completed, resumed.State);
        Assert.False(scheduler.TryGetStagePause(PipelineStage.Translation, out _));
        Assert.Equal(1, scheduler.CircuitBreakerTrips);
    }

    [Fact]
    public async Task Echo_Suppressed_Segment_Does_Not_Count_As_Stage_Failure()
    {
        var queue = GenerousQueue();
        var spy = new SpyEchoSuppressor(
            text => text == "S1" ? EchoDecision.Suppressed(EchoSuppressionStrategy.TextSimilarity) : EchoDecision.Accept);
        await using var scheduler = new SegmentScheduler(
            new ProbeRecognizer(finishDelayMs: 5),
            new ProbeTranslator(5, null),
            new ISpeechSynthesizer[] { new ProbeSynthesizer(_ => 2, frameDelayMs: 1) },
            queue,
            echoSuppressor: spy,
            circuitOptions: new StageCircuitOptions
            {
                FailureThreshold = 1,
                PauseDuration = TimeSpan.FromSeconds(30),
            });

        var segment = NewSegment(1);
        scheduler.Submit(segment, Audio(1));
        await PlayToEndAsync(scheduler, queue);

        Assert.Equal(SegmentDropReason.EchoSuppressed, segment.DropReason);
        Assert.Equal(0, scheduler.CircuitBreakerTrips);
        Assert.False(scheduler.TryGetStagePause(PipelineStage.Translation, out _));
        Assert.Equal(0L, scheduler.StagePausedDrops);
    }

    /// <summary>模拟播放线程：按帧取用、报告首帧/末帧，直到所有段到终态。</summary>
    private static async Task<PlaybackLog> PlayToEndAsync(SegmentScheduler scheduler, PlaybackQueue queue, int delayPerFrameMs = 0)
    {
        var log = new PlaybackLog();
        var buffer = new byte[queue.FrameBytes];
        var deadline = Stopwatch.StartNew();

        while (true)
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(15))
            {
                var states = string.Join(
                    "；",
                    scheduler.Segments.Select(segment => $"{segment.Id}={segment.State}/{segment.DropReason}"));
                throw new TimeoutException($"等待调度器空闲超时（待定 {scheduler.PendingCount} 段；{states}；欠载 {queue.Underruns}）。");
            }

            if (queue.TryReadFrame(buffer, out var frame))
            {
                if (frame.IsUnderrun)
                {
                    log.Underruns++;
                    await Task.Delay(1);
                    continue;
                }

                log.Order.Add(frame.SegmentId);
                if (frame.IsSegmentFirst)
                {
                    scheduler.NotifySegmentPlaying(frame.SegmentId);
                }

                if (frame.IsSegmentEnd)
                {
                    scheduler.NotifySegmentPlayed(frame.SegmentId);
                }

                if (delayPerFrameMs > 0)
                {
                    await Task.Delay(delayPerFrameMs);
                }

                continue;
            }

            if (scheduler.PendingCount == 0)
            {
                return log;
            }

            await Task.Delay(2);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5))
            {
                return false;
            }

            await Task.Delay(2);
        }

        return true;
    }

    private static async Task<PlaybackFrame> WaitForFirstFrameAsync(PlaybackQueue queue)
    {
        var buffer = new byte[queue.FrameBytes];
        var deadline = Stopwatch.StartNew();

        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (queue.TryReadFrame(buffer, out var frame) && !frame.IsUnderrun)
            {
                return frame;
            }

            await Task.Delay(2);
        }

        throw new TimeoutException("等待首帧超时。");
    }

    private static void UpdateMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    private sealed class PlaybackLog
    {
        public List<string> Order { get; } = new();

        public int Underruns { get; set; }
    }

    /// <summary>回声抑制替身：按判定函数返回结果，并记录播放登记与判定入参，用于验证接入位置与时刻口径。</summary>
    private sealed class SpyEchoSuppressor(Func<string, EchoDecision> decide) : IEchoSuppressor
    {
        private readonly object _gate = new();
        private readonly List<PlaybackRecord> _recordings = new();
        private readonly List<(string Text, TimeSpan CapturedAt)> _evaluations = new();

        public IReadOnlyList<PlaybackRecord> Recordings
        {
            get
            {
                lock (_gate)
                {
                    return _recordings.ToArray();
                }
            }
        }

        public IReadOnlyList<(string Text, TimeSpan CapturedAt)> Evaluations
        {
            get
            {
                lock (_gate)
                {
                    return _evaluations.ToArray();
                }
            }
        }

        public void RegisterPlayback(PlaybackRecord playback)
        {
            lock (_gate)
            {
                _recordings.Add(playback);
            }
        }

        public EchoDecision Evaluate(string sourceText, TimeSpan capturedAt)
        {
            lock (_gate)
            {
                _evaluations.Add((sourceText, capturedAt));
            }

            return decide(sourceText);
        }
    }

    /// <summary>识别替身：按段音频首字节产出「S{段号}」，记录会话并发上限（D-16 要求恒为 1）。</summary>
    private sealed class ProbeRecognizer(int finishDelayMs) : ISpeechRecognizer
    {
        private readonly int _finishDelayMs = finishDelayMs;
        private int _active;

        public int MaxConcurrent;

        public int Sessions;

        public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateMax(ref MaxConcurrent, Interlocked.Increment(ref _active));
            Interlocked.Increment(ref Sessions);
            return Task.FromResult<IRecognitionSession>(new Session(this));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Release() => Interlocked.Decrement(ref _active);

        private sealed class Session(ProbeRecognizer owner) : IRecognitionSession
        {
            private byte[] _audio = Array.Empty<byte>();
            private bool _released;

            public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _audio = pcm.ToArray();
                return ValueTask.CompletedTask;
            }

            public async Task<string> FinishAsync(CancellationToken cancellationToken)
            {
                try
                {
                    if (owner._finishDelayMs > 0)
                    {
                        await Task.Delay(owner._finishDelayMs, cancellationToken);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    return _audio.Length > 0 ? $"S{_audio[0]}" : "S0";
                }
                finally
                {
                    Release();
                }
            }

            public ValueTask DisposeAsync()
            {
                Release();
                return ValueTask.CompletedTask;
            }

            private void Release()
            {
                if (!_released)
                {
                    _released = true;
                    owner.Release();
                }
            }
        }
    }

    /// <summary>翻译替身：默认把「S{n}」翻成「T{n}」，可指定某段失败，并记录并发上限。</summary>
    private sealed class ProbeTranslator(int delayMs, Func<string, bool>? failFor) : ITranslator
    {
        private int _active;

        public int MaxConcurrent;

        public async Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken)
        {
            UpdateMax(ref MaxConcurrent, Interlocked.Increment(ref _active));
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (failFor?.Invoke(sourceText) == true)
                {
                    throw new ProviderException("MT", "替身注入的翻译失败。");
                }

                return $"T{sourceText.TrimStart('S')}";
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    /// <summary>合成替身：按译文决定帧数，可注入帧间延迟，并记录同一客户端的并发调用数。</summary>
    private sealed class ProbeSynthesizer(Func<string, int> framesFor, int frameDelayMs) : ISpeechSynthesizer
    {
        private int _active;

        public int MaxConcurrent;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
            string text,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            UpdateMax(ref MaxConcurrent, Interlocked.Increment(ref _active));
            try
            {
                var frames = framesFor(text);
                for (var index = 0; index < frames; index++)
                {
                    if (frameDelayMs > 0)
                    {
                        await Task.Delay(frameDelayMs, cancellationToken);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new byte[FrameBytes];
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>可控时钟：熔断暂停期不依赖真实等待，由用例显式推进。</summary>
    private sealed class ManualClock
    {
        private long _ticks;

        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }
}
