using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 验证 WASAPI 环回采集：先启动采集，再用默认播放设备播一段自生成正弦音，
/// 统计采集回调次数、字节数与峰值。用于证明「系统混音可采」这一最容易受设备/会话影响的环节。
/// </summary>
internal static class LoopbackCheck
{
    public static int Run(int seconds)
    {
        Console.WriteLine("[loopback] 开始验证 WASAPI 环回采集…");

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            using var audioClient = device.CreateAudioClient();
            var mix = audioClient.MixFormat;

            Console.WriteLine($"[loopback] 默认播放设备：{device.FriendlyName}");
            Console.WriteLine($"[loopback] 混音格式：{mix.SampleRate}Hz / {mix.Channels}ch / {mix.BitsPerSample}bit / {mix.Encoding}");

            long totalBytes = 0;
            var callbacks = 0;
            double peak = 0;

            using var capture = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithLoopbackCapture()
                .WithSharedMode()
                .Build();
            capture.DataAvailable += (buffer, flags, devicePosition, qpcPosition) =>
            {
                Interlocked.Increment(ref callbacks);
                Interlocked.Add(ref totalBytes, buffer.Length);
                var currentPeak = Peak(buffer, capture.WaveFormat);
                if (currentPeak > peak)
                {
                    peak = currentPeak;
                }
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null)
                {
                    Console.WriteLine($"[loopback] 采集异常：{e.Exception.GetType().Name}: {e.Exception.Message}");
                }
            };

            capture.StartRecording();
            Thread.Sleep(500);

            var tone = CreateTone(mix, TimeSpan.FromSeconds(2), 440, 0.25);
            var provider = new BufferedWaveProvider(mix) { DiscardOnBufferOverflow = true };
            provider.AddSamples(tone, 0, tone.Length);

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            using var output = new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithLatency(100)
                .Build();
            output.Init(provider);
            output.Play();

            var remaining = TimeSpan.FromSeconds(seconds) - elapsed.Elapsed - TimeSpan.FromMilliseconds(300);
            if (remaining > TimeSpan.Zero)
            {
                Thread.Sleep(remaining);
            }

            capture.StopRecording();
            output.Stop();
            Thread.Sleep(200);

            Console.WriteLine($"[loopback] 回调次数：{callbacks}，累计字节：{totalBytes}，峰值：{peak:F4}，采集时长：{elapsed.Elapsed.TotalSeconds:F1}s");

            if (callbacks == 0 || totalBytes == 0)
            {
                Console.WriteLine("[loopback] 结果：FAIL - 未收到任何采集数据。可能原因：系统未播放声音、");
                Console.WriteLine("           远程会话无音频设备、设备被独占或环回不可用。");
                return 1;
            }

            if (peak <= 0.005)
            {
                Console.WriteLine("[loopback] 结果：FAIL - 收到数据但全为静音，无法确认采集链路有效。");
                return 1;
            }

            Console.WriteLine($"[loopback] 结果：PASS - 环回采集在 {seconds} 秒窗口内收到有效音频。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[loopback] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static bool IsFloatFormat(WaveFormat format)
        => format.Encoding == WaveFormatEncoding.IeeeFloat
           || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);

    private static byte[] CreateTone(WaveFormat format, TimeSpan duration, double frequency, double gain)
    {
        var frameCount = (int)(format.SampleRate * duration.TotalSeconds);
        var buffer = new byte[frameCount * format.BlockAlign];

        for (var frame = 0; frame < frameCount; frame++)
        {
            var sample = Math.Sin(2 * Math.PI * frequency * frame / format.SampleRate) * gain;
            for (var channel = 0; channel < format.Channels; channel++)
            {
                var offset = frame * format.BlockAlign + channel * (format.BitsPerSample / 8);
                if (IsFloatFormat(format))
                {
                    BitConverter.GetBytes((float)sample).CopyTo(buffer, offset);
                }
                else if (format.BitsPerSample == 16)
                {
                    BitConverter.GetBytes((short)(sample * short.MaxValue)).CopyTo(buffer, offset);
                }
                else
                {
                    throw new NotSupportedException($"不支持的设备混音格式：{format}");
                }
            }
        }

        return buffer;
    }

    private static double Peak(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        double peak = 0;

        if (IsFloatFormat(format))
        {
            for (var i = 0; i + 4 <= buffer.Length; i += 4)
            {
                peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer[i..])));
            }
        }
        else if (format.BitsPerSample == 16)
        {
            for (var i = 0; i + 2 <= buffer.Length; i += 2)
            {
                peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buffer[i..]) / 32768.0));
            }
        }

        return peak;
    }
}
