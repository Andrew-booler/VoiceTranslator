using System.Diagnostics;
using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 三段并行管线与播放队列取证（M2-4）：全部使用替身，不联网、不占用音频设备、不需要密钥（NFR-09）。
/// 验证 docs/翻译流水线设计.md §2 的跨段并行与并发上限、§4 的积压丢弃，以及 docs/音频链路设计.md §5 的欠载补静音。
/// </summary>
internal static class PipelineCheck
{
    private const int FramesPerSegment = 60; // 60 × 20ms = 1.2s 译文音频
    private const int SegmentCount = 7;
    private const int FailTranslationAt = 4;

    public static async Task<int> RunAsync(TtsConfiguration? tts = null)
    {
        var ttsConfiguration = tts ?? new TtsConfiguration();
        Console.WriteLine("[pipeline] 三段并行管线取证：ASR → 翻译 → TTS → 播放队列（全替身，无声、无网络）");
        Console.WriteLine($"[pipeline] 参数：{SegmentCount} 段、每段 {FramesPerSegment * 20}ms 译文音频、播放 20ms/帧、待播上限 5000ms/3 段");
        Console.WriteLine($"[pipeline] 配置 providers.tts.concurrency={ttsConfiguration.Concurrency}"
                          + $"（默认 {TtsConfiguration.DefaultConcurrency}；2 路需 2 个客户端实例 / 2 条连接，默认关闭）；"
                          + $"本次用 {2} 个替身验证并发上限可达 2");

        var queue = new PlaybackQueue(maxPendingAudioMs: 5000, maxPendingSegments: 3);
        var recognizer = new SyntheticRecognizer();
        var translator = new SyntheticTranslator();
        var clients = new ISpeechSynthesizer[]
        {
            new SyntheticSynthesizer(segment => segment == 1 ? 60 : 8),
            new SyntheticSynthesizer(segment => segment == 1 ? 60 : 8),
        };

        await using var scheduler = new SegmentScheduler(recognizer, translator, clients, queue);

        var segments = new List<Segment>();
        for (var index = 1; index <= SegmentCount; index++)
        {
            var capturedAt = scheduler.Now;
            var segment = new Segment($"s-{index:D6}", Language.Zh, capturedAt - TimeSpan.FromSeconds(1.2), capturedAt);
            var pcm = new byte[640];
            pcm[0] = (byte)index;
            scheduler.Submit(segment, pcm);
            segments.Add(segment);
        }

        var playbackOrder = await PlayAsync(scheduler, queue);

        Console.WriteLine();
        foreach (var segment in scheduler.Segments)
        {
            var drop = segment.DropReason is { } reason ? $"（{reason}：{segment.DropDetail}）" : string.Empty;
            var latency = segment.Latency is { } value ? $"{value.TotalMilliseconds:F0}ms" : "无（未送入设备）";
            Console.WriteLine($"[pipeline] {segment.Id}：{segment.State}{drop}；SL {latency}");
        }

        Console.WriteLine();
        Console.WriteLine($"[pipeline] 播放顺序：{string.Join(" → ", playbackOrder)}");
        Console.WriteLine($"[pipeline] 翻译最大并发 {scheduler.MaxTranslationConcurrency}（上限 {SegmentScheduler.DefaultTranslationConcurrency}）");
        Console.WriteLine($"[pipeline] 合成最大并发 {scheduler.MaxSynthesisConcurrency}（客户端池 {clients.Length}）");
        Console.WriteLine($"[pipeline] 积压丢弃 {scheduler.BacklogDrops} 段（FR-404）；欠载补静音 {queue.Underruns} 次（FR-405）");

        var problems = new List<string>();
        if (!IsStrictlyOrdered(playbackOrder))
        {
            problems.Add("播放顺序与提交顺序不一致");
        }

        if (scheduler.BacklogDrops < 1)
        {
            problems.Add("未触发积压丢弃（FR-404）");
        }

        if (queue.Underruns < 1)
        {
            problems.Add("未触发欠载补静音（FR-405）");
        }

        if (scheduler.MaxSynthesisConcurrency != clients.Length)
        {
            problems.Add($"合成未按客户端池并发（实测 {scheduler.MaxSynthesisConcurrency}）");
        }

        if (scheduler.MaxTranslationConcurrency > SegmentScheduler.DefaultTranslationConcurrency)
        {
            problems.Add($"翻译并发超过上限（实测 {scheduler.MaxTranslationConcurrency}）");
        }

        var failed = scheduler.Segments.First(segment => segment.Id == $"s-{FailTranslationAt:D6}");
        if (failed.State != SegmentState.Dropped || failed.DropReason != SegmentDropReason.TranslationFailed)
        {
            problems.Add($"段 {FailTranslationAt} 未按翻译失败隔离（{failed.State}/{failed.DropReason}）");
        }

        if (scheduler.Segments.All(segment => segment.State != SegmentState.Completed))
        {
            problems.Add("没有任何段播完");
        }

        if (scheduler.Segments.Any(segment => segment.State == SegmentState.Dropped
                                             && segment.DropReason is not (SegmentDropReason.PlaybackBacklog or SegmentDropReason.TranslationFailed)))
        {
            problems.Add("出现非预期丢弃原因");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[pipeline] 结果：PASS（并行、段序、积压丢弃、欠载填充与失败隔离均符合设计）");
            return 0;
        }

        Console.WriteLine($"[pipeline] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    /// <summary>模拟播放线程：按 20ms 帧实时取用，报告首帧/末帧（SL 与 Completed 的触发点）。</summary>
    private static async Task<List<string>> PlayAsync(SegmentScheduler scheduler, PlaybackQueue queue)
    {
        var order = new List<string>();
        var buffer = new byte[queue.FrameBytes];
        var clock = Stopwatch.StartNew();
        var nextFrameAt = TimeSpan.Zero;
        var deadline = TimeSpan.FromSeconds(120);

        while (true)
        {
            if (clock.Elapsed > deadline)
            {
                throw new TimeoutException("管线取证超时。");
            }

            if (queue.TryReadFrame(buffer, out var frame))
            {
                if (!frame.IsUnderrun)
                {
                    if (!order.Contains(frame.SegmentId))
                    {
                        order.Add(frame.SegmentId);
                    }

                    if (frame.IsSegmentFirst)
                    {
                        scheduler.NotifySegmentPlaying(frame.SegmentId);
                    }

                    if (frame.IsSegmentEnd)
                    {
                        scheduler.NotifySegmentPlayed(frame.SegmentId);
                    }
                }

                // 数据帧与欠载静音帧都按 20ms 节拍推进，等价于真实声卡的出帧节奏。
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
                return order;
            }

            await Task.Delay(5);
        }
    }

    private static bool IsStrictlyOrdered(List<string> playbackOrder)
    {
        for (var index = 1; index < playbackOrder.Count; index++)
        {
            if (string.CompareOrdinal(playbackOrder[index - 1], playbackOrder[index]) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int ParseSegmentIndex(string text) => int.Parse(new string(text.Where(char.IsDigit).ToArray()));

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

    /// <summary>识别替身：业务耗时 30ms，按音频首字节产出「第N段」，用于给每段不同译文与失败注入。</summary>
    private sealed class SyntheticRecognizer : ISpeechRecognizer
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
                await Task.Delay(30, cancellationToken);
                return $"第{_pcm[0]}段";
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>翻译替身：业务耗时 20ms，第 <see cref="FailTranslationAt"/> 段注入失败，验证失败隔离（FR-205、NFR-12）。</summary>
    private sealed class SyntheticTranslator : ITranslator
    {
        public async Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            var index = ParseSegmentIndex(sourceText);
            if (index == FailTranslationAt)
            {
                throw new ProviderException("MT", "替身注入的翻译失败。");
            }

            return $"Segment {index}";
        }
    }

    /// <summary>合成替身：按段号决定帧间隔，段 1 慢于播放以触发欠载。</summary>
    private sealed class SyntheticSynthesizer(Func<int, int> frameDelayMilliseconds) : ISpeechSynthesizer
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
                var delay = frameDelayMilliseconds(ParseSegmentIndex(text));
                for (var frame = 0; frame < FramesPerSegment; frame++)
                {
                    await Task.Delay(delay, cancellationToken);
                    yield return new byte[PlaybackQueue.DefaultFrameBytes];
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
