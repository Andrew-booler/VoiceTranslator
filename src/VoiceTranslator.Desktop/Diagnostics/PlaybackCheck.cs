using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 真实设备播放链路取证（M2-5）：PlaybackQueue → PlaybackPump → WASAPI 默认输出设备。
/// 合成侧用替身产出 0.5 秒 440Hz 正弦（无网络、无密钥），播放线程按 20ms 帧取用并回推段状态，
/// 验证 docs/音频链路设计.md §5 的「队列 → 设备」实现与 SL 打点是否真的落在设备写入之后。
/// 会出声（0.5 秒正弦），不做听感判定。
/// </summary>
internal static class PlaybackCheck
{
    private const int ToneFrames = 25; // 25 × 20ms = 0.5s

    public static async Task<int> RunAsync(AudioOutputConfiguration? outputConfiguration = null)
    {
        var output = outputConfiguration ?? new AudioOutputConfiguration();
        Console.WriteLine("[playback] 真实设备播放：PlaybackQueue → PlaybackPump → 默认输出设备（0.5s 440Hz 正弦）");
        Console.WriteLine($"[playback] 待播上限（audio.output.*）：{output.BacklogMaxAudioMs}ms / {output.BacklogMaxSegments} 段");

        using var player = new WasapiPcmPlayer();
        Console.WriteLine($"[playback] 输出设备：{player.DeviceName}（{player.MixFormat.SampleRate}Hz/{player.MixFormat.Channels}ch/{player.MixFormat.BitsPerSample}bit）");

        var queue = output.CreatePlaybackQueue();
        await using var scheduler = new SegmentScheduler(
            new PassthroughRecognizer(),
            new PassthroughTranslator(),
            new ISpeechSynthesizer[] { new ToneSynthesizer() },
            queue);

        using var pumpStop = new CancellationTokenSource();
        var pump = new PlaybackPump(
            queue,
            player,
            segmentId => scheduler.NotifySegmentPlaying(segmentId),
            segmentId => scheduler.NotifySegmentPlayed(segmentId));
        var pumpTask = pump.RunAsync(pumpStop.Token);

        var capturedAt = scheduler.Now;
        var segment = new Segment("s-000001", Language.Zh, capturedAt - TimeSpan.FromSeconds(1), capturedAt);
        scheduler.Submit(segment, new byte[PlaybackQueue.DefaultFrameBytes]);

        var idle = await WaitForIdleAsync(scheduler);
        pumpStop.Cancel();
        await pumpTask;
        await DrainAsync(player);

        Console.WriteLine($"[playback] 段状态：{segment.State}（{segment.DropDetail ?? "无丢弃"}）");
        Console.WriteLine($"[playback] 写入设备：{pump.FramesWritten} 帧（期望 {ToneFrames}），欠载补静音 {queue.Underruns} 次（FR-405）");
        Console.WriteLine(segment.Latency is { } latency
            ? $"[playback] SL（源语音结束 → 首帧送入设备）：{latency.TotalMilliseconds:F0}ms"
            : "[playback] SL：无打点（首帧未送入设备）");

        var problems = new List<string>();
        if (!idle)
        {
            problems.Add("等待会话空闲超时（段未播完）");
        }

        if (segment.State != SegmentState.Completed)
        {
            problems.Add($"段未完成（{segment.State}/{segment.DropReason}）");
        }

        if (segment.Latency is null)
        {
            problems.Add("首帧未送达设备（SL 无打点）");
        }

        if (pump.FramesWritten < ToneFrames)
        {
            problems.Add($"写入设备帧数不足（{pump.FramesWritten} < {ToneFrames}）");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[playback] 结果：PASS（队列取帧 → 设备写入 → 段完成，SL 打点在写入设备之后）");
            return 0;
        }

        Console.WriteLine($"[playback] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    private static async Task<bool> WaitForIdleAsync(SegmentScheduler scheduler)
    {
        try
        {
            await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task DrainAsync(WasapiPcmPlayer player)
    {
        var deadline = Stopwatch.StartNew();
        while (!player.IsDrained && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50);
        }

        await Task.Delay(200); // 等设备把最后一块缓冲播完
    }

    /// <summary>识别替身：直接返回可翻译文本，不关心音频内容。</summary>
    private sealed class PassthroughRecognizer : ISpeechRecognizer
    {
        public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IRecognitionSession>(new Session());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Session : IRecognitionSession
        {
            public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }

            public async Task<string> FinishAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(5, cancellationToken);
                return "播放链路测试";
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>翻译替身：原样返回，避免引入网络与延迟。</summary>
    private sealed class PassthroughTranslator : ITranslator
    {
        public Task<string> TranslateAsync(
            string sourceText,
            Language sourceLanguage,
            Language targetLanguage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(sourceText);
        }
    }

    /// <summary>合成替身：产出 0.5 秒 440Hz 正弦（16kHz / 单声道 / 16bit），首帧即可播。</summary>
    private sealed class ToneSynthesizer : ISpeechSynthesizer
    {
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
            string text,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var frame = 0; frame < ToneFrames; frame++)
            {
                await Task.Delay(5, cancellationToken);
                yield return ToneFrame(frame);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static byte[] ToneFrame(int frame)
        {
            var samplesPerFrame = PlaybackQueue.DefaultFrameBytes / 2;
            var buffer = new byte[PlaybackQueue.DefaultFrameBytes];
            for (var index = 0; index < samplesPerFrame; index++)
            {
                var sample = frame * samplesPerFrame + index;
                var value = Math.Sin(2 * Math.PI * 440 * sample / PcmFormat.Speech16kMono.SampleRate) * 0.25;
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(index * 2), (short)(value * short.MaxValue));
            }

            return buffer;
        }
    }
}
