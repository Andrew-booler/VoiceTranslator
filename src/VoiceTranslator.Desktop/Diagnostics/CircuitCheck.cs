using System.Diagnostics;
using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 阶段熔断取证（M2-6）：全替身、可控时钟、无声、无网络、不需要密钥（NFR-09）。
/// 验证 docs/翻译流水线设计.md §5.2 的「同阶段连续失败暂停」：触发、暂停期丢弃（StagePaused）、
/// 暂停到期恢复、以及「成功即清零连续计数」。
/// 阈值与暂停时长在此入口显式注入（3 段 / 1000ms），不改变生产默认值（5 段 / 30s）。
/// </summary>
internal static class CircuitCheck
{
    private const int FailureThreshold = 3;
    private const int PauseMilliseconds = 1000;
    private const int FramesPerSegment = 4;

    public static async Task<int> RunAsync()
    {
        Console.WriteLine("[circuit] 阶段熔断取证：ASR → 翻译 → TTS → 播放队列（全替身，可控时钟）");
        Console.WriteLine($"[circuit] 参数：阈值 {FailureThreshold} 段连续失败、暂停 {PauseMilliseconds}ms；生产默认 5 段 / 30s");

        var clock = new ManualClock();
        var translator = new FlakyTranslator();
        var queue = new PlaybackQueue(maxPendingAudioMs: 60_000, maxPendingSegments: 16);

        await using var scheduler = new SegmentScheduler(
            new CannedRecognizer(),
            translator,
            new ISpeechSynthesizer[] { new ToneSynthesizer() },
            queue,
            clock: () => clock.Now,
            circuitOptions: new StageCircuitOptions
            {
                FailureThreshold = FailureThreshold,
                PauseDuration = TimeSpan.FromMilliseconds(PauseMilliseconds),
            });

        var segments = new List<Segment>();
        var index = 0;

        // 1. 连续三段翻译失败 → 触发熔断。
        translator.ShouldFail = true;
        for (var attempt = 0; attempt < FailureThreshold; attempt++)
        {
            segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        }

        translator.ShouldFail = false;
        var tripsAfterFailures = scheduler.CircuitBreakerTrips;
        var paused = scheduler.TryGetStagePause(PipelineStage.Translation, out var remaining);

        // 2. 暂停期内投递的段直接丢弃，不得进入翻译。
        var duringPause = await SubmitAndDrainAsync(scheduler, queue, clock, ++index);
        segments.Add(duringPause);

        // 3. 暂停到期后恢复：仅处理新段（D-02），历史段不补。
        clock.Advance(TimeSpan.FromMilliseconds(PauseMilliseconds));
        var resumed = await SubmitAndDrainAsync(scheduler, queue, clock, ++index);
        segments.Add(resumed);
        var stillPaused = scheduler.TryGetStagePause(PipelineStage.Translation, out _);

        // 4. 成功清零：2 次失败 → 1 次成功 → 2 次失败，距阈值仍差 1，不得再次触发。
        translator.ShouldFail = true;
        segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        translator.ShouldFail = false;
        segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        translator.ShouldFail = true;
        segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        segments.Add(await SubmitAndDrainAsync(scheduler, queue, clock, ++index));
        translator.ShouldFail = false;

        var tripsAfterReset = scheduler.CircuitBreakerTrips;

        Console.WriteLine();
        foreach (var segment in segments)
        {
            var drop = segment.DropReason is { } reason ? $"（{reason}：{segment.DropDetail}）" : string.Empty;
            var translation = segment.TranslationStartedAt is null ? "未投递翻译" : "已投递翻译";
            Console.WriteLine($"[circuit] {segment.Id}：{segment.State}{drop}；{translation}");
        }

        Console.WriteLine();
        Console.WriteLine($"[circuit] 触发次数 {tripsAfterFailures}（连续 {FailureThreshold} 段失败后）；"
                          + $"暂停查询：{(paused ? $"暂停中，剩余 {remaining.TotalMilliseconds:F0}ms" : "未暂停")}");
        Console.WriteLine($"[circuit] 暂停期丢弃 {scheduler.StagePausedDrops} 段（StagePaused）；"
                          + $"到期后查询：{(stillPaused ? "仍在暂停" : "已恢复")}");
        Console.WriteLine($"[circuit] 恢复后新段终态：{resumed.State}；成功清零后再累计 2 次失败后触发次数 {tripsAfterReset}");
        Console.WriteLine($"[circuit] 识别/合成阶段暂停查询："
                          + $"识别 {(scheduler.TryGetStagePause(PipelineStage.Recognition, out _) ? "暂停中" : "正常")}、"
                          + $"合成 {(scheduler.TryGetStagePause(PipelineStage.Synthesis, out _) ? "暂停中" : "正常")}");

        var problems = new List<string>();
        if (tripsAfterFailures != 1)
        {
            problems.Add($"连续 {FailureThreshold} 段翻译失败后触发次数应为 1（实测 {tripsAfterFailures}）");
        }

        if (!paused)
        {
            problems.Add("触发后翻译阶段未进入暂停");
        }

        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMilliseconds(PauseMilliseconds))
        {
            problems.Add($"暂停剩余时长不合理（{remaining.TotalMilliseconds:F0}ms）");
        }

        if (duringPause.State != SegmentState.Dropped || duringPause.DropReason != SegmentDropReason.StagePaused)
        {
            problems.Add($"暂停期内的段未被 StagePaused 丢弃（{duringPause.State}/{duringPause.DropReason}）");
        }

        if (duringPause.DropDetail?.Contains("翻译", StringComparison.Ordinal) != true
            || duringPause.DropDetail?.Contains("剩余", StringComparison.Ordinal) != true)
        {
            problems.Add($"暂停期丢弃说明未写清阶段与剩余时长（{duringPause.DropDetail}）");
        }

        if (duringPause.TranslationStartedAt is not null)
        {
            problems.Add("暂停期内的段仍投递了翻译");
        }

        if (stillPaused)
        {
            problems.Add("暂停到期后未恢复");
        }

        if (resumed.State != SegmentState.Completed)
        {
            problems.Add($"恢复后的新段未正常处理（{resumed.State}/{resumed.DropReason}）");
        }

        if (tripsAfterReset != 1)
        {
            problems.Add($"成功未清零连续计数，触发次数变为 {tripsAfterReset}");
        }

        if (scheduler.StagePausedDrops != 1)
        {
            problems.Add($"StagePaused 丢弃计数不符（{scheduler.StagePausedDrops}）");
        }

        if (!segments.Take(FailureThreshold).All(segment =>
                segment.State == SegmentState.Dropped && segment.DropReason == SegmentDropReason.TranslationFailed))
        {
            problems.Add("前若干段未按翻译失败结束");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[circuit] 结果：PASS（触发、暂停期丢弃、到期恢复与成功清零均符合设计）");
            return 0;
        }

        Console.WriteLine($"[circuit] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    /// <summary>提交一段并把队列里的音频播完，返回该段；分多次提交保证失败顺序确定。</summary>
    private static async Task<Segment> SubmitAndDrainAsync(
        SegmentScheduler scheduler,
        PlaybackQueue queue,
        ManualClock clock,
        int index)
    {
        var capturedAt = clock.Now;
        var segment = new Segment($"s-{index:D6}", Language.Zh, capturedAt, capturedAt + TimeSpan.FromMilliseconds(10));
        var pcm = new byte[PlaybackQueue.DefaultFrameBytes];
        pcm[0] = (byte)index;
        scheduler.Submit(segment, pcm);

        var buffer = new byte[queue.FrameBytes];
        var deadline = Stopwatch.StartNew();
        while (scheduler.PendingCount > 0)
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException($"熔断取证等待段 {segment.Id} 终态超时（{segment.State}/{segment.DropReason}）。");
            }

            if (queue.TryReadFrame(buffer, out var frame) && !frame.IsUnderrun)
            {
                if (frame.IsSegmentFirst)
                {
                    scheduler.NotifySegmentPlaying(frame.SegmentId);
                }

                if (frame.IsSegmentEnd)
                {
                    scheduler.NotifySegmentPlayed(frame.SegmentId);
                }
            }

            await Task.Delay(2);
        }

        return segment;
    }

    /// <summary>可控时钟：熔断暂停期不依赖真实等待，用推进时钟模拟到期（FR-702 仍只用单调时刻）。</summary>
    private sealed class ManualClock
    {
        private long _ticks;

        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    /// <summary>识别替身：按段音频首字节给出「S{段号}」。</summary>
    private sealed class CannedRecognizer : ISpeechRecognizer
    {
        public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IRecognitionSession>(new Session());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Session : IRecognitionSession
        {
            private byte[] _pcm = Array.Empty<byte>();

            public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _pcm = pcm.ToArray();
                return ValueTask.CompletedTask;
            }

            public async Task<string> FinishAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(2, cancellationToken);
                return _pcm.Length == 0 ? "S0" : $"S{_pcm[0]}";
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>翻译替身：按开关注入失败，并记录是否被调用（暂停期的段不应有调用）。</summary>
    private sealed class FlakyTranslator : ITranslator
    {
        public bool ShouldFail { get; set; }

        public async Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken)
        {
            await Task.Delay(2, cancellationToken);
            if (ShouldFail)
            {
                throw new ProviderException("MT", "替身注入的翻译失败。");
            }

            return $"T{sourceText.TrimStart('S')}";
        }
    }

    /// <summary>合成替身：固定 4 帧（80ms）静音音频。</summary>
    private sealed class ToneSynthesizer : ISpeechSynthesizer
    {
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
            string text,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var frame = 0; frame < FramesPerSegment; frame++)
            {
                await Task.Delay(1, cancellationToken);
                yield return new byte[PlaybackQueue.DefaultFrameBytes];
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
