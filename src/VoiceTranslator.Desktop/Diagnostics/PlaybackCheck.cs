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
/// 真实设备播放链路取证（M2-5、M2-9）：PlaybackQueue → PlaybackPump → WASAPI 默认输出设备。
/// 合成侧用替身产出 0.5 秒 440Hz 正弦（无网络、无密钥），播放线程按 20ms 帧取用并回推段状态，
/// 验证 docs/音频链路设计.md §5 的「队列 → 设备」实现、SL 打点落在设备写入之后，
/// 以及 §7 的音量/静音立即生效与空闲释放设备后按需重建（空闲阈值在此缩短便于取证）。
/// 会出声（默认音量下 3×0.5 秒正弦），不做听感判定。
/// </summary>
internal static class PlaybackCheck
{
    private const int ToneFrames = 25; // 25 × 20ms = 0.5s

    public static async Task<int> RunAsync(AudioOutputConfiguration? outputConfiguration = null)
    {
        var output = outputConfiguration ?? new AudioOutputConfiguration();
        var idleTimeout = TimeSpan.FromMilliseconds(800);

        Console.WriteLine("[playback] 真实设备播放：PlaybackQueue → PlaybackPump → 默认输出设备（每段 0.5s 440Hz 正弦）");
        Console.WriteLine($"[playback] 配置（audio.output.*）：待播上限 {output.BacklogMaxAudioMs}ms / {output.BacklogMaxSegments} 段，"
                          + $"volume={output.Volume}，mute={output.Mute}");
        Console.WriteLine($"[playback] 空闲释放阈值取 {idleTimeout.TotalMilliseconds:F0}ms"
                          + $"（生产默认 {WasapiPcmPlayer.DefaultIdleTimeout.TotalSeconds:F0}s，此处缩短便于取证）");

        using var player = new WasapiPcmPlayer(idleTimeout, output.Volume, output.Mute);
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
            (segmentId, _) => scheduler.NotifySegmentPlaying(segmentId),
            (segmentId, _) => scheduler.NotifySegmentPlayed(segmentId));
        var pumpTask = pump.RunAsync(pumpStop.Token);

        // 段 1：按配置音量播放。
        var first = Submit(scheduler, 1);
        var firstIdle = await WaitForIdleAsync(scheduler);

        // 段 2：静音播放——仍照常出帧与推进段状态，只是写静音。
        player.Mute = true;
        var muted = Submit(scheduler, 2);
        var mutedIdle = await WaitForIdleAsync(scheduler);
        player.Mute = output.Mute;

        // 空闲超过阈值后设备应被释放；下一次写入按需重建。
        var released = await WaitUntilAsync(() => player.IsReleased, TimeSpan.FromSeconds(5));
        var reopenedBefore = player.ReopenCount;
        var resumed = Submit(scheduler, 3);
        var resumedIdle = await WaitForIdleAsync(scheduler);
        var reopenCount = player.ReopenCount;

        pumpStop.Cancel();
        await pumpTask;
        await DrainAsync(player);

        foreach (var segment in new[] { first, muted, resumed })
        {
            Console.WriteLine($"[playback] {segment.Id}：{segment.State}（{segment.DropDetail ?? "无丢弃"}）");
        }

        Console.WriteLine($"[playback] 写入设备：{pump.FramesWritten} 帧（期望 ≥ {ToneFrames * 3}），"
                          + $"欠载补静音 {queue.Underruns} 次（FR-405）");
        Console.WriteLine(first.Latency is { } latency
            ? $"[playback] SL（源语音结束 → 首帧送入设备）：{latency.TotalMilliseconds:F0}ms"
            : "[playback] SL：无打点（首帧未送入设备）");
        Console.WriteLine($"[playback] 音量/静音：volume={player.Volume}、mute={player.Mute}（静音段仍播完）；"
                          + $"空闲释放：{(released ? "已释放" : "未释放")}；重建次数 {reopenCount}（重建前 {reopenedBefore}）");

        var problems = new List<string>();
        if (!firstIdle || !mutedIdle || !resumedIdle)
        {
            problems.Add("等待会话空闲超时（有段未播完）");
        }

        if (first.State != SegmentState.Completed || muted.State != SegmentState.Completed
            || resumed.State != SegmentState.Completed)
        {
            problems.Add($"存在未完成的段（{first.State}/{muted.State}/{resumed.State}）");
        }

        if (first.Latency is null)
        {
            problems.Add("首帧未送达设备（SL 无打点）");
        }

        if (pump.FramesWritten < ToneFrames * 3)
        {
            problems.Add($"写入设备帧数不足（{pump.FramesWritten} < {ToneFrames * 3}）");
        }

        if (!released)
        {
            problems.Add($"空闲 {idleTimeout.TotalMilliseconds:F0}ms 后设备未释放");
        }

        if (reopenCount <= reopenedBefore)
        {
            problems.Add($"设备释放后未按需重建（重建次数 {reopenCount}）");
        }

        if (Math.Abs(player.Volume - output.Volume) > 1e-9)
        {
            problems.Add($"音量未按配置生效（{player.Volume} ≠ {output.Volume}）");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[playback] 结果：PASS（队列取帧 → 设备写入 → 段完成；音量/静音生效，空闲释放后按需重建）");
            return 0;
        }

        Console.WriteLine($"[playback] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    private static Segment Submit(SegmentScheduler scheduler, int index)
    {
        var capturedAt = scheduler.Now;
        var segment = new Segment($"s-{index:D6}", Language.Zh, capturedAt - TimeSpan.FromSeconds(1), capturedAt);
        scheduler.Submit(segment, new byte[PlaybackQueue.DefaultFrameBytes]);
        return segment;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > timeout)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return true;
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
