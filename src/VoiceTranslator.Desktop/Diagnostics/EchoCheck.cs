using System.Diagnostics;
using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 回声抑制接入管线取证（M2-5）：全替身，无声、无网络、不需要密钥（NFR-09）。
/// 验证 docs/翻译流水线设计.md §1.5 的判定位置（识别完成之后、投递翻译之前）、
/// 两策略命中与按方案计数，以及 docs/音频链路设计.md §6 的「播放区间按实际出队时刻登记」。
/// 策略参数取自配置 audio.echo.*（§8），关闭时本项跳过。
/// </summary>
internal static class EchoCheck
{
    /// <summary>每段译文音频 0.4s（20 帧 × 20ms），播放按 20ms 节拍实时推进。</summary>
    private const int FramesPerSegment = 20;

    /// <summary>播放侧故意延迟启动的时长：用来证明播放区间不是合成完成时刻。</summary>
    private const int PlaybackStartDelayMilliseconds = 300;

    private const string FirstSourceText = "今天天气很好，我们下午去公园散步吧";
    private const string EchoWindowText = "随便说一句新内容";           // 只在时间窗内，靠策略 ① 命中
    private const string EchoTextText = "the weather is nice today";    // 已离开时间窗，靠策略 ② 命中
    private const string NormalText = "completely different words here"; // 既不在窗口也不相似
    private const string TranslatedText = "The weather is nice today";

    public static async Task<int> RunAsync(AudioEchoConfiguration? echoConfiguration = null)
    {
        var echo = echoConfiguration ?? new AudioEchoConfiguration();
        Console.WriteLine("[echo] 回声抑制管线取证：ASR → 回声判定 → 翻译 → TTS → 播放队列（全替身，无声、无网络）");
        Console.WriteLine($"[echo] 参数（audio.echo.*）：leadGuard={echo.WindowLeadGuardMs}ms, tailGuard={echo.WindowTailGuardMs}ms, "
                          + $"textSimilarityThreshold={echo.TextSimilarityThreshold}, textLookback={echo.TextLookbackMs}ms");

        // 回声抑制只对「采集音频里可能含本应用播报」的音源启用；本项验证链本身，按系统混音口径传入。
        var chain = echo.CreateEchoSuppressor("system");
        if (chain is null)
        {
            Console.WriteLine("[echo] audio.echo.enabled=false：回声抑制已按配置关闭，本项跳过（段不会被抑制）。");
            return 0;
        }

        var queue = new PlaybackQueue(maxPendingAudioMs: 60_000, maxPendingSegments: 16);
        var tailGuard = TimeSpan.FromMilliseconds(echo.WindowTailGuardMs);
        var lookback = TimeSpan.FromMilliseconds(echo.TextLookbackMs);

        await using var scheduler = new SegmentScheduler(
            new CannedRecognizer(),
            new CannedTranslator(),
            new ISpeechSynthesizer[] { new ToneSynthesizer() },
            queue,
            echoSuppressor: chain);

        // 段 1：正常播完，登记完整播放区间。播放故意晚 300ms 开始，用来验证登记取的是实际出队时刻。
        var played = new Segment("s-000001", Language.Zh, TimeSpan.Zero, TimeSpan.FromMilliseconds(10));
        scheduler.Submit(played, Audio(1));
        await WaitUntilAsync(() => queue.PendingSegments > 0, "段 1 首帧入队");
        await Task.Delay(PlaybackStartDelayMilliseconds);
        await PlayAsync(scheduler, queue);

        var playStart = played.FirstPlaybackFrameSubmittedAt;
        var playEnd = played.EndedAt;
        var synthesisAt = played.SynthesisFirstFrameAt;
        if (playStart is null || playEnd is null || synthesisAt is null)
        {
            Console.WriteLine("[echo] FAIL：段 1 没有完整的播放打点，无法验证播放区间登记。");
            return 1;
        }

        var startDelay = playStart.Value - synthesisAt.Value;

        // 段 2：采集结束时刻取段 1 的实际播放起点 → 落在播放时间窗内，策略 ① 命中。
        var windowEcho = NewSegment(2, playStart.Value);
        scheduler.Submit(windowEcho, Audio(2));
        await WaitForOutcomeAsync(windowEcho, scheduler, queue);

        // 段 3：采集结束时刻在尾保护带之后、仍在文本回溯内，文本与已播译文一致 → 策略 ② 命中。
        var textEchoAt = playEnd.Value + tailGuard + TimeSpan.FromMilliseconds(300);
        var textEcho = NewSegment(3, textEchoAt);
        scheduler.Submit(textEcho, Audio(3));
        await WaitForOutcomeAsync(textEcho, scheduler, queue);

        // 段 4：既在文本回溯之外，也不与已播内容相似 → 正常翻译、合成并播完。
        var normalAt = playEnd.Value + lookback + TimeSpan.FromSeconds(5);
        var normal = NewSegment(4, normalAt);
        scheduler.Submit(normal, Audio(4));
        await PlayAsync(scheduler, queue);

        Console.WriteLine();
        foreach (var segment in scheduler.Segments)
        {
            var drop = segment.DropReason is { } reason ? $"（{reason}：{segment.DropDetail}）" : string.Empty;
            var translation = segment.TranslationStartedAt is null ? "未投递翻译" : "已投递翻译";
            Console.WriteLine($"[echo] {segment.Id}：{segment.State}{drop}；{translation}；原文「{segment.SourceText}」");
        }

        var counts = scheduler.EchoSuppressedByStrategy;
        Console.WriteLine();
        Console.WriteLine($"[echo] 播放起点相对合成首帧：{startDelay.TotalMilliseconds:F0}ms（播放侧人为延迟 {PlaybackStartDelayMilliseconds}ms）");
        Console.WriteLine($"[echo] 播放区间：s-000001 [{playStart.Value.TotalMilliseconds:F0}ms, {playEnd.Value.TotalMilliseconds:F0}ms]");
        Console.WriteLine($"[echo] 回声命中（按方案）：播放时间窗 {Count(counts, EchoSuppressionStrategy.PlaybackWindow)}，"
                          + $"文本相似度 {Count(counts, EchoSuppressionStrategy.TextSimilarity)}；合计 {scheduler.EchoSuppressedCount}（FR-107）");
        Console.WriteLine($"[echo] 段 2 采集结束 {windowEcho.PcmEnd.TotalMilliseconds:F0}ms、段 3 采集结束 {textEcho.PcmEnd.TotalMilliseconds:F0}ms、"
                          + $"段 4 采集结束 {normal.PcmEnd.TotalMilliseconds:F0}ms（同一会话单调时钟）");

        var problems = new List<string>();
        if (tailGuard + TimeSpan.FromMilliseconds(300) >= lookback)
        {
            problems.Add(
                $"当前配置下策略②无法取证：尾保护带 {tailGuard.TotalMilliseconds:F0}ms + 300ms 不小于 textLookbackMs {lookback.TotalMilliseconds:F0}ms");
        }

        if (played.State != SegmentState.Completed)
        {
            problems.Add($"段 1 未播完（{played.State}/{played.DropReason}）");
        }

        if (startDelay < TimeSpan.FromMilliseconds(PlaybackStartDelayMilliseconds - 50))
        {
            problems.Add($"播放起点未按实际出队时刻登记（仅晚 {startDelay.TotalMilliseconds:F0}ms）");
        }

        if (windowEcho.State != SegmentState.Dropped || windowEcho.DropReason != SegmentDropReason.EchoSuppressed)
        {
            problems.Add($"段 2 未被时间窗抑制（{windowEcho.State}/{windowEcho.DropReason}）");
        }

        if (windowEcho.DropDetail?.Contains("播放时间窗", StringComparison.Ordinal) != true)
        {
            problems.Add($"段 2 命中方案不是策略①（{windowEcho.DropDetail}）");
        }

        if (windowEcho.TranslationStartedAt is not null)
        {
            problems.Add("段 2 命中回声后仍投递了翻译");
        }

        if (textEcho.State != SegmentState.Dropped || textEcho.DropReason != SegmentDropReason.EchoSuppressed)
        {
            problems.Add($"段 3 未被文本相似度抑制（{textEcho.State}/{textEcho.DropReason}）");
        }

        if (textEcho.DropDetail?.Contains("文本相似度", StringComparison.Ordinal) != true)
        {
            problems.Add($"段 3 命中方案不是策略②（{textEcho.DropDetail}）");
        }

        if (normal.State != SegmentState.Completed)
        {
            problems.Add($"段 4 被误抑（{normal.State}/{normal.DropReason}）");
        }

        if (Count(counts, EchoSuppressionStrategy.PlaybackWindow) != 1
            || Count(counts, EchoSuppressionStrategy.TextSimilarity) != 1)
        {
            problems.Add("按方案计数与命中不符");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[echo] 结果：PASS（判定位置、两策略命中、按方案计数与按实际出队时刻登记均符合设计）");
            return 0;
        }

        Console.WriteLine($"[echo] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    /// <summary>段的采集结束时刻由本入口显式给定，用来构造「窗口内 / 窗口外」两类回声。</summary>
    private static Segment NewSegment(int index, TimeSpan capturedAt) =>
        new($"s-{index:D6}", Language.Zh, capturedAt - TimeSpan.FromSeconds(1), capturedAt);

    private static byte[] Audio(int index)
    {
        var pcm = new byte[PlaybackQueue.DefaultFrameBytes];
        pcm[0] = (byte)index;
        return pcm;
    }

    private static int Count(IReadOnlyDictionary<EchoSuppressionStrategy, int> counts, EchoSuppressionStrategy strategy) =>
        counts.TryGetValue(strategy, out var value) ? value : 0;

    /// <summary>模拟播放线程：20ms/帧取用并报告首帧/末帧，直到没有待处理段。</summary>
    private static async Task PlayAsync(SegmentScheduler scheduler, PlaybackQueue queue)
    {
        var buffer = new byte[queue.FrameBytes];
        var clock = Stopwatch.StartNew();
        var nextFrameAt = TimeSpan.Zero;

        while (true)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30))
            {
                throw new TimeoutException("回声取证播放超时。");
            }

            if (queue.TryReadFrame(buffer, out var frame))
            {
                if (!frame.IsUnderrun)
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

                nextFrameAt += TimeSpan.FromMilliseconds(20);
                var wait = nextFrameAt - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait);
                }

                continue;
            }

            if (scheduler.PendingCount == 0)
            {
                return;
            }

            await Task.Delay(5);
        }
    }

    /// <summary>等待段到达终态；被丢弃的段没有音频，不再驱动播放。超时说明判定未命中，交给结论报 FAIL。</summary>
    private static async Task WaitForOutcomeAsync(Segment segment, SegmentScheduler scheduler, PlaybackQueue queue)
    {
        var buffer = new byte[queue.FrameBytes];
        var clock = Stopwatch.StartNew();
        while (!Segment.IsTerminal(segment.State))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5))
            {
                return;
            }

            // 万一被判为非回声，这里也要把它的音频播掉，避免后续段堵在队列里。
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

            await Task.Delay(5);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException($"等待{what}超时。");
            }

            await Task.Delay(5);
        }
    }

    /// <summary>识别替身：按段号给出固定文本，便于构造「回声文本 / 正常文本」。</summary>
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
                await Task.Delay(10, cancellationToken);
                return _pcm.Length == 0 ? NormalText : _pcm[0] switch
                {
                    1 => FirstSourceText,
                    2 => EchoWindowText,
                    3 => EchoTextText,
                    _ => NormalText,
                };
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>翻译替身：统一产出与段 3 回声文本一致的译文，用来验证策略 ②。</summary>
    private sealed class CannedTranslator : ITranslator
    {
        public async Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken)
        {
            await Task.Delay(10, cancellationToken);
            return TranslatedText;
        }
    }

    /// <summary>合成替身：每段固定 20 帧（0.4s）静音音频，帧间 2ms。</summary>
    private sealed class ToneSynthesizer : ISpeechSynthesizer
    {
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
            string text,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var frame = 0; frame < FramesPerSegment; frame++)
            {
                await Task.Delay(2, cancellationToken);
                yield return new byte[PlaybackQueue.DefaultFrameBytes];
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
