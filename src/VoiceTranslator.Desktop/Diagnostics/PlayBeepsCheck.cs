using System.Buffers.Binary;
using System.Diagnostics;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 「指定应用」取证用的合成音源（`--play-beeps [秒数]`）：在本进程里循环播放
/// 1.2s / 440Hz 提示音 + 0.8s 静音，交给生产的 <see cref="WasapiPcmPlayer"/> 送出。
///
/// 用途：指定应用音源（进程环回）需要**另一个进程**在出声才能取证。会话侧用
/// `--app &lt;该进程 pid&gt;` 指向本进程，即可在没有真实第三方应用时复现「目标应用在说话」。
/// 本入口只出声、不采集、不联网。
/// </summary>
internal static class PlayBeepsCheck
{
    private const int BeepFrames = 60;   // 60 × 20ms = 1.2s
    private const int GapFrames = 40;    // 40 × 20ms = 0.8s

    public static int Run(string[] args)
    {
        var seconds = 30;
        foreach (var arg in args.Skip(1))
        {
            if (int.TryParse(arg, out var value))
            {
                seconds = Math.Clamp(value, 1, 600);
            }
        }

        Console.WriteLine($"[beeps] 模拟目标应用音源：本进程 pid {Environment.ProcessId}，循环 1.2s 提示音 + 0.8s 静音，共 {seconds}s");

        using var player = new WasapiPcmPlayer();
        Console.WriteLine($"[beeps] 输出设备：{player.DeviceName}");

        var beepFrameBytes = PlaybackQueue.DefaultFrameBytes;
        var clock = Stopwatch.StartNew();
        var nextAt = TimeSpan.Zero;
        var frame = 0;
        var cycle = BeepFrames + GapFrames;

        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var inBeep = frame % cycle < BeepFrames;
            player.Enqueue(inBeep ? ToneFrame(frame) : new byte[beepFrameBytes]);
            frame++;

            nextAt += TimeSpan.FromMilliseconds(20);
            var wait = nextAt - clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                Thread.Sleep(wait);
            }
            else if (wait < TimeSpan.FromMilliseconds(-200))
            {
                // 被挂起过：重新对齐节拍，不追补（与采集侧 D-02 同口径）。
                nextAt = clock.Elapsed;
            }
        }

        Thread.Sleep(200);
        Console.WriteLine($"[beeps] 结束：共写入 {frame} 帧（20ms/帧）。");
        return 0;
    }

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
