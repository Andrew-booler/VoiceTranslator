using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 验证播报声道偏置（`--verify-pan [left|right]`）：把一段 440Hz 正弦音按偏置写入默认输出设备，
/// 同时用 WASAPI 环回采集默认输出端点的**原始立体声**，比较左右声道 RMS。
/// 预期：目标声道有明显能量，另一声道接近 0；设备不足双声道时应报「降级」。
/// </summary>
internal static class PanCheck
{
    public static int Run(string[] args)
    {
        var requested = args.Skip(1).FirstOrDefault(a =>
            a.Equals("left", StringComparison.OrdinalIgnoreCase) || a.Equals("right", StringComparison.OrdinalIgnoreCase));
        var bias = ChannelBiasRules.Parse(requested ?? "right");
        if (bias == OutputChannelBias.None)
        {
            bias = OutputChannelBias.Right;
        }

        var side = bias == OutputChannelBias.Left ? "左" : "右";
        Console.WriteLine($"[pan] 目标：译文仅{side}声道（另一侧应为静音）");

        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithLoopbackCapture().Build();
        var format = recorder.WaveFormat;
        Console.WriteLine($"[pan] 输出设备：{device.FriendlyName}");
        Console.WriteLine($"[pan] 环回采集格式：{format.SampleRate}Hz / {format.Channels}ch / {format.BitsPerSample}bit / {format.Encoding}");

        using (recorder)
        {
            if (format.Channels < 2)
            {
                Console.WriteLine($"[pan] 设备只有 {format.Channels} 个声道：偏置会降级为正常输出（符合预期，但无法验证左右分离）。");
                return 2;
            }

            var sums = new double[2];
            var frames = new long[1];
            recorder.DataAvailable += (buffer, _, _, _) => Accumulate(buffer, format, sums, frames);
            recorder.StartRecording();

            var player = new WasapiPcmPlayer(null, 1.0, false, bias);
            try
            {
                player.Enqueue(CreateTone(TimeSpan.FromSeconds(1.5)));
                Console.WriteLine($"[pan] 已向设备写入 1.5s 偏置正弦音（设备格式：{player.MixFormat.Channels}ch）；等待环回采集…");
                Thread.Sleep(2200);
                Console.WriteLine($"[pan] 偏置降级={player.IsBiasDegraded}（设备声道数 < 2 时为 True）");
            }
            finally
            {
                player.Dispose();
                recorder.StopRecording();
            }

            var count = Math.Max(1, frames[0]);
            var rmsLeft = Math.Sqrt(sums[0] / count);
            var rmsRight = Math.Sqrt(sums[1] / count);
            Console.WriteLine($"[pan] 采集帧数={frames[0]}｜左 RMS={rmsLeft:F4}｜右 RMS={rmsRight:F4}");

            var target = bias == OutputChannelBias.Left ? rmsLeft : rmsRight;
            var other = bias == OutputChannelBias.Left ? rmsRight : rmsLeft;
            var pass = target > 0.01 && other < Math.Max(0.002, target / 20);
            Console.WriteLine(pass
                ? $"[pan] PASS：目标（{side}）有能量、另一侧接近静音"
                : $"[pan] FAIL：目标={target:F4}、另一侧={other:F4}（预期目标 >0.01 且另一侧 < 目标/20）");
            return pass ? 0 : 1;
        }
    }

    private static void Accumulate(ReadOnlySpan<byte> buffer, WaveFormat format, double[] sums, long[] frames)
    {
        var bytesPerSample = format.BitsPerSample / 8;
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                      || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        var blockAlign = bytesPerSample * format.Channels;
        var frameCount = buffer.Length / blockAlign;

        for (var index = 0; index < frameCount; index++)
        {
            var offset = index * blockAlign;
            var left = Read(buffer.Slice(offset), isFloat, bytesPerSample);
            var right = Read(buffer.Slice(offset + bytesPerSample), isFloat, bytesPerSample);
            sums[0] += left * left;
            sums[1] += right * right;
        }

        frames[0] += frameCount;
    }

    private static double Read(ReadOnlySpan<byte> buffer, bool isFloat, int bytesPerSample)
    {
        if (isFloat && bytesPerSample == 4)
        {
            return BitConverter.ToSingle(buffer);
        }

        return bytesPerSample == 2 ? BitConverter.ToInt16(buffer) / 32768.0 : 0;
    }

    private static byte[] CreateTone(TimeSpan duration)
    {
        const int sampleRate = 16_000;
        var samples = (int)(duration.TotalSeconds * sampleRate);
        var pcm = new byte[samples * 2];
        for (var index = 0; index < samples; index++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * index / sampleRate) * 0.25 * short.MaxValue);
            pcm[index * 2] = (byte)(value & 0xFF);
            pcm[index * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }

        return pcm;
    }
}
