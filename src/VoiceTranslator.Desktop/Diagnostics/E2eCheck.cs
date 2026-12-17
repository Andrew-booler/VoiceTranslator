using System.Diagnostics;
using System.Text;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 单段闭环取证（M1 出口，M2-5 起走正式播放路径）：音频 → ASR → 翻译 → TTS → 播放队列 → 队列泵 → 默认输出设备，
/// 并打印各阶段耗时。未提供 WAV 时用 TTS 合成一句中文作为源音频（自环，只用于跑通链路，不构成识别准确率证据）。
/// 文件输入没有实时采集，段按「刚采完」处理：<c>PcmEnd</c> = 提交时刻，因此 SL 只含处理与排队延迟。
/// 取证链路不接回声抑制：多段复用同一段音频会被判成回声，掩盖链路本身的问题（回声见 `--verify-echo`）。
/// </summary>
internal static class E2eCheck
{
    /// <summary>自环源音频文本：约 5～6 秒，满足 M1 出口「5～10 秒中文音频」的取证要求。</summary>
    private const string SelfLoopSentence =
        "今天天气很好，我们下午去公园散步吧。顺便去看看附近新开的那家书店，听说里面还有咖啡区。";

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        Console.WriteLine("[e2e] 单段闭环：音频 → ASR → 翻译 → TTS → 播放");

        var providers = configuration.Providers;
        if (!providers.Asr.HasApiKey || !providers.Mt.HasApiKey || !providers.Tts.HasApiKey)
        {
            Console.WriteLine("[e2e] FAIL：三家密钥未齐备，先执行 --verify-config 查看来源。");
            return 1;
        }

        if (!string.Equals(providers.Asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[e2e] FAIL：providers.asr.type={providers.Asr.Type}，M1 只实现 aliyun（Fun-ASR realtime）。");
            return 1;
        }

        var (wavPath, language, segments) = ParseArguments(args);

        await using var recognizer = new AliyunSpeechRecognizer(
            providers.Asr.ApiKey,
            AliyunSpeechRecognizer.DefaultModel,
            ResolveEndpoint(providers.Asr.Endpoint, AliyunSpeechRecognizer.DefaultEndpoint));
        await using var synthesizer = new AliyunSpeechSynthesizer(
            providers.Tts.ApiKey,
            providers.Tts.Type,
            providers.Tts.Voice,
            providers.Tts.Speed);
        var translator = new AliyunTranslator(providers.Mt.ApiKey, providers.Mt.Type);

        PcmAudio audio;
        if (wavPath is not null)
        {
            audio = WavPcmReader.Read(wavPath);
            Console.WriteLine($"[e2e] 源音频：{wavPath}（{audio.Duration.TotalSeconds:F2}s）");
        }
        else
        {
            Console.WriteLine($"[e2e] 未提供 WAV，改用 TTS 自环音频：「{SelfLoopSentence}」");
            audio = await SynthesizeSourceAsync(synthesizer, SelfLoopSentence);
            Console.WriteLine($"[e2e] 自环音频就绪：{audio.Duration.TotalSeconds:F2}s");
        }

        using var player = new WasapiPcmPlayer();
        Console.WriteLine($"[e2e] 输出设备：{player.DeviceName}（{player.MixFormat.SampleRate}Hz/{player.MixFormat.Channels}ch/{player.MixFormat.BitsPerSample}bit）");

        using var translatedPcm = new MemoryStream();
        var queue = new PlaybackQueue();
        await using var scheduler = new SegmentScheduler(
            recognizer,
            translator,
            new ISpeechSynthesizer[] { synthesizer },
            queue);

        using var pumpStop = new CancellationTokenSource();
        var pump = new PlaybackPump(
            queue,
            new TeeSink(player, translatedPcm),
            (segmentId, _) => scheduler.NotifySegmentPlaying(segmentId),
            (segmentId, _) => scheduler.NotifySegmentPlayed(segmentId));
        var pumpTask = pump.RunAsync(pumpStop.Token);

        var results = new List<Segment>();

        foreach (var index in Enumerable.Range(1, segments))
        {
            Console.WriteLine();
            Console.WriteLine($"[e2e] --- 第 {index}/{segments} 段 ---");
            // 文件输入没有实时采集：把提交时刻当作「源语音结束」，SL 即处理与排队延迟。
            var capturedAt = scheduler.Now;
            var segment = new Segment($"s-{index:D6}", language, capturedAt - audio.Duration, capturedAt);

            var stopwatch = Stopwatch.StartNew();
            scheduler.Submit(segment, audio.Pcm);
            await scheduler.WaitForIdleAsync();
            stopwatch.Stop();

            results.Add(segment);
            Report(segment, stopwatch.Elapsed);

            if (segment.State != SegmentState.Completed)
            {
                break;
            }
        }

        pumpStop.Cancel();
        await pumpTask;

        await DrainAsync(player);

        Console.WriteLine();
        Console.WriteLine($"[e2e] ASR 连接次数：{recognizer.ConnectionCount}（段数 {results.Count}；段间复用成立时应为 1，D-16/Q-11）");
        Console.WriteLine($"[e2e] TTS 连接次数：{synthesizer.ConnectionCount}");
        Console.WriteLine($"[e2e] 播放队列：写入设备 {pump.FramesWritten} 帧（20ms/帧），欠载补静音 {queue.Underruns} 次（FR-405）");

        var ok = results.Count == segments
                 && results.All(result => result.State == SegmentState.Completed)
                 && translatedPcm.Length > 0;
        if (translatedPcm.Length > 0)
        {
            var outputPath = WriteWav(translatedPcm.ToArray());
            Console.WriteLine($"[e2e] 译文音频：{outputPath}（{translatedPcm.Length / (double)PcmFormat.Speech16kMono.BytesPerSecond:F2}s）");
        }

        Console.WriteLine($"[e2e] 结果：{(ok ? "PASS（一段音频产出并播放了可播放译文音频）" : "FAIL（见上方段状态）")}");
        return ok ? 0 : 1;
    }

    private static (string? WavPath, Language Language, int Segments) ParseArguments(string[] args)
    {
        string? wavPath = null;
        var language = Language.Zh;
        var segments = 1;

        for (var index = 1; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument.Equals("--segments", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < args.Length && int.TryParse(args[index + 1], out var count))
                {
                    segments = Math.Clamp(count, 1, 5);
                    index++;
                }
            }
            else if (argument.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                language = Language.Zh;
            }
            else if (argument.Equals("en", StringComparison.OrdinalIgnoreCase))
            {
                language = Language.En;
            }
            else
            {
                wavPath = argument;
            }
        }

        return (wavPath, language, segments);
    }

    private static Uri ResolveEndpoint(string endpoint, Uri fallback) =>
        string.IsNullOrWhiteSpace(endpoint) ? fallback : new Uri(endpoint);

    private static async Task<PcmAudio> SynthesizeSourceAsync(ISpeechSynthesizer synthesizer, string text)
    {
        using var stream = new MemoryStream();
        await foreach (var frame in synthesizer.SynthesizeAsync(text, CancellationToken.None))
        {
            stream.Write(frame.Span);
        }

        var pcm = stream.ToArray();
        return new PcmAudio(pcm, TimeSpan.FromSeconds(pcm.Length / (double)PcmFormat.Speech16kMono.BytesPerSecond));
    }

    private static async Task DrainAsync(WasapiPcmPlayer player)
    {
        var deadline = Stopwatch.StartNew();
        while (!player.IsDrained && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        await Task.Delay(200); // 等设备把最后一块缓冲播完
    }

    /// <summary>把播放队列交出的帧同时落盘与送设备：WAV 供人工复核译文音频。</summary>
    private sealed class TeeSink(WasapiPcmPlayer player, Stream mirror) : IPlaybackSink
    {
        public void Write(ReadOnlySpan<byte> pcm)
        {
            mirror.Write(pcm);
            player.Write(pcm);
        }
    }

    private static void Report(Segment segment, TimeSpan total)
    {
        Console.WriteLine();
        var drop = segment.DropReason is { } reason
            ? $"（{reason}：{segment.DropDetail ?? "无说明"}）"
            : string.Empty;
        Console.WriteLine($"[e2e] 段状态：{segment.State}{drop}");
        Console.WriteLine($"[e2e] 原文：「{segment.SourceText ?? "（空）"}」");
        Console.WriteLine($"[e2e] 译文：「{segment.TranslatedText ?? "（空）"}」");
        PrintMark("识别完成", segment.RecognitionCompletedAt, segment.PcmEnd);
        PrintMark("翻译完成", segment.TranslationCompletedAt, segment.PcmEnd);
        PrintMark("TTS 首帧", segment.SynthesisFirstFrameAt, segment.PcmEnd);
        PrintMark("首帧送入播放", segment.FirstPlaybackFrameSubmittedAt, segment.PcmEnd);

        if (segment.Latency is { } latency)
        {
            Console.WriteLine($"[e2e] SL（源语音结束 → 首帧送入播放）：{latency.TotalMilliseconds:F0}ms");
        }

        Console.WriteLine($"[e2e] 总耗时（提交 → 该段播完）：{total.TotalMilliseconds:F0}ms");
        Console.WriteLine("[e2e] 口径备注：文件输入没有实时采集，PcmEnd 取提交时刻，SL 只含处理与排队延迟；"
                          + "首段仍含一次性建连（翻译 TLS、合成 WS），跨段比较时需剔除。");
    }

    private static void PrintMark(string label, TimeSpan? at, TimeSpan baseline)
    {
        var value = at is { } timestamp ? $"{(timestamp - baseline).TotalMilliseconds:F0}ms" : "未到达";
        Console.WriteLine($"[e2e]   {label}：{value}（相对源语音结束）");
    }

    private static string WriteWav(byte[] pcm)
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "e2e");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, $"e2e-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
        using var writer = new BinaryWriter(File.Create(path));

        const short channels = 1;
        const short bitsPerSample = 16;
        var sampleRate = PcmFormat.Speech16kMono.SampleRate;

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + pcm.Length);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(pcm.Length);
        writer.Write(pcm);
        return path;
    }
}
