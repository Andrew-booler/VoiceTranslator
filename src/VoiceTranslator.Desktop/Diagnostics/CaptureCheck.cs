using System.Buffers.Binary;
using System.Diagnostics;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 采集链路取证（M2）：WASAPI 采集 → 统一格式转换 → 环形缓冲，统计回调、字节、丢弃与电平。
/// 系统混音模式会先播一段 440Hz 正弦音作为可采内容；麦克风模式需人工说话，静音即判 FAIL。
/// </summary>
internal static class CaptureCheck
{
    private const double SilencePeakThreshold = 0.005;

    public static int Run(string[] args)
    {
        var microphone = args.Skip(1).Any(a => a.Equals("--mic", StringComparison.OrdinalIgnoreCase));
        var appTarget = ParseAppArg(args);
        var toneRequested = args.Skip(1).Any(a => a.Equals("--tone", StringComparison.OrdinalIgnoreCase));
        var seconds = ParseSeconds(args);
        var source = appTarget is not null
            ? AudioInputSource.Application
            : microphone ? AudioInputSource.Microphone : AudioInputSource.SystemMix;

        Console.WriteLine($"[capture] 开始验证采集链路：音源={Describe(source, appTarget)}，窗口={seconds}s");

        WasapiPcmPlayer? player = null;
        try
        {
            using var capture = CreateCapture(source, appTarget);
            Console.WriteLine($"[capture] 采集设备：{capture.DeviceName}");
            Console.WriteLine($"[capture] 设备格式：{Describe(capture.DeviceFormat)}");
            Console.WriteLine($"[capture] 环形缓冲：{capture.Buffer.Capacity / (double)PcmFormat.Speech16kMono.BytesPerSecond:F1}s（丢最旧，不阻塞采集）");

            capture.Start();
            var stopwatch = Stopwatch.StartNew();

            var selfTone = source == AudioInputSource.SystemMix
                           || (source == AudioInputSource.Application && (IsSelfTarget(appTarget) || toneRequested));
            if (selfTone)
            {
                player = new WasapiPcmPlayer();
                player.Enqueue(CreateTone(TimeSpan.FromSeconds(2)));
                Console.WriteLine($"[capture] 已向默认输出设备播放 2s / 440Hz 正弦音（本应用进程输出），输出设备：{player.DeviceName}");
                if (source == AudioInputSource.Application && !IsSelfTarget(appTarget))
                {
                    Console.WriteLine("[capture] 隔离取证：本应用播放的音频不应进入目标进程的环回采集。");
                }
            }
            else if (source == AudioInputSource.Application)
            {
                Console.WriteLine($"[capture] 指定应用模式：请在 {seconds}s 窗口内让目标应用持续播放声音，否则判 FAIL。");
            }
            else
            {
                Console.WriteLine("[capture] 麦克风模式：请对着麦克风说话 2 秒以上，否则判 FAIL。");
            }

            var readBuffer = new byte[PcmFormat.Speech16kMono.BytesPerSecond];
            long consumed = 0;
            long sampleCount = 0;
            double sumSquares = 0;
            double peak = 0;

            while (stopwatch.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                Thread.Sleep(50);
                int read;
                while ((read = capture.Buffer.Read(readBuffer)) > 0)
                {
                    consumed += read;
                    for (var offset = 0; offset + 2 <= read; offset += 2)
                    {
                        var sample = BinaryPrimitives.ReadInt16LittleEndian(readBuffer.AsSpan(offset)) / 32768.0;
                        peak = Math.Max(peak, Math.Abs(sample));
                        sumSquares += sample * sample;
                        sampleCount++;
                    }
                }
            }

            capture.Stop();
            var elapsed = stopwatch.Elapsed.TotalSeconds;

            var converted = capture.Buffer.TotalWrittenBytes;
            var dropped = capture.Buffer.DroppedBytes;
            var rms = sampleCount == 0 ? 0 : Math.Sqrt(sumSquares / sampleCount);
            var rmsDbfs = rms <= 0 ? double.NegativeInfinity : 20 * Math.Log10(rms);
            var convertedSeconds = converted / (double)PcmFormat.Speech16kMono.BytesPerSecond;

            Console.WriteLine($"[capture] 采集窗口：{elapsed:F1}s");
            Console.WriteLine($"[capture] 回调次数：{capture.CallbackCount}，设备字节：{capture.DeviceBytes}，统一格式字节：{converted}（≈{convertedSeconds:F2}s）");
            Console.WriteLine($"[capture] 环形缓冲丢弃：{dropped} 字节，读取消费：{consumed} 字节");
            Console.WriteLine($"[capture] 峰值：{peak:F4}，RMS：{rmsDbfs:F1} dBFS");

            if (capture.Error is { } error)
            {
                Console.WriteLine($"[capture] 结果：FAIL - 采集异常 {error.GetType().Name}: {error.Message}");
                return 1;
            }

            if (capture.CallbackCount == 0 || converted == 0)
            {
                Console.WriteLine("[capture] 结果：FAIL - 未收到任何采集数据。可能原因：系统未播放声音、设备被独占、");
                Console.WriteLine("           远程会话无音频设备，或系统静音时环回停止回调（R-03，未验证）。");
                return 1;
            }

            if (source == AudioInputSource.Application && !IsSelfTarget(appTarget) && selfTone)
            {
                // 指定应用 + 本应用播放：应采到「目标进程没有声音」的静音帧，本应用的输出不应出现。
                if (peak < SilencePeakThreshold)
                {
                    Console.WriteLine("[capture] 结果：PASS - 指定应用模式下未采集到本应用播放的音频（进程环回按进程过滤）。");
                    return 0;
                }

                Console.WriteLine($"[capture] 结果：FAIL - 指定应用模式下采集到本应用播放的音频（峰值 {peak:F4}），"
                                  + "进程环回未能隔离本应用输出。");
                return 1;
            }

            if (peak < SilencePeakThreshold)
            {
                Console.WriteLine("[capture] 结果：FAIL - 采集到数据但电平过低（全静音），无法确认采集链路有效。");
                return 1;
            }

            if (convertedSeconds < elapsed * 0.5)
            {
                Console.WriteLine($"[capture] 结果：FAIL - 统一格式音频只有 {convertedSeconds:F2}s，明显少于采集窗口，疑似转换链丢数据。");
                return 1;
            }

            Console.WriteLine("[capture] 结果：PASS - 采集 → 下混/重采样 → 环形缓冲链路可用。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[capture] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            player?.Dispose();
        }
    }

    private static int ParseSeconds(string[] args)
    {
        foreach (var arg in args.Skip(1))
        {
            if (int.TryParse(arg, out var seconds))
            {
                return Math.Clamp(seconds, 2, 60);
            }
        }

        return 5;
    }

    /// <summary>解析 <c>--app &lt;进程名|pid|self&gt;</c>；self 表示本进程（诊断自播自采，闭环验证）。</summary>
    private static string? ParseAppArg(string[] args)
    {
        for (var index = 1; index + 1 < args.Length; index++)
        {
            if (args[index].Equals("--app", StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static bool IsSelfTarget(string? appTarget) =>
        appTarget is not null && appTarget.Equals("self", StringComparison.OrdinalIgnoreCase);

    private static ISpeechCapture CreateCapture(AudioInputSource source, string? appTarget)
    {
        if (appTarget is null)
        {
            return new WasapiSpeechCapture(source, null, TimeSpan.FromSeconds(30));
        }

        var target = IsSelfTarget(appTarget) ? Environment.ProcessId.ToString() : appTarget;
        var (processId, name) = ProcessLoopbackCapture.ResolveTarget(target);
        Console.WriteLine($"[capture] 目标应用：{name}（pid {processId}，进程树环回）");
        return new ProcessLoopbackCapture(processId, name, TimeSpan.FromSeconds(30));
    }

    private static string Describe(AudioInputSource source, string? appTarget) => source switch
    {
        AudioInputSource.SystemMix => "系统混音（WASAPI Loopback）",
        AudioInputSource.Microphone => "麦克风（WASAPI Capture）",
        _ => $"指定应用（进程环回，目标={appTarget}）",
    };

    private static string Describe(NAudio.Wave.WaveFormat format)
        => $"{format.SampleRate}Hz / {format.Channels}ch / {format.BitsPerSample}bit / {format.Encoding}";

    /// <summary>生成统一格式（16kHz / 单声道 / 16bit）正弦音，交给生产播放器送到默认输出设备。</summary>
    private static byte[] CreateTone(TimeSpan duration)
    {
        var samples = (int)(PcmFormat.Speech16kMono.SampleRate * duration.TotalSeconds);
        var buffer = new byte[samples * 2];
        for (var index = 0; index < samples; index++)
        {
            var value = Math.Sin(2 * Math.PI * 440 * index / PcmFormat.Speech16kMono.SampleRate) * 0.25;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(index * 2), (short)(value * short.MaxValue));
        }

        return buffer;
    }
}
