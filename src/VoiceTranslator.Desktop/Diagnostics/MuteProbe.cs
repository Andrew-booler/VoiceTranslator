using System.Diagnostics;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 系统静音行为取证（FR-105 兜底）：临时把默认输出端点静音，采集系统混音并跑 VAD，
/// 观察静音时是否仍有回调、是否还会切出段（即是否还能产生字幕），结束后恢复原静音状态。
/// 这一步会短暂改变系统音频状态（默认设备静音数秒），只在诊断入口显式调用。
/// </summary>
internal static class MuteProbe
{
    public static async Task<int> RunAsync(int seconds)
    {
        seconds = Math.Clamp(seconds, 3, 30);
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        var originalMute = device.AudioEndpointVolume.Mute;
        Console.WriteLine($"[mute] 默认输出端点：{device.FriendlyName}；当前静音={originalMute}；将静音 {seconds}s 后恢复");

        WasapiSpeechCapture? capture = null;
        try
        {
            device.AudioEndpointVolume.Mute = true;
            Console.WriteLine($"[mute] 已设置静音={device.AudioEndpointVolume.Mute}，开始采集系统混音…");

            capture = new WasapiSpeechCapture(AudioInputSource.SystemMix, null, TimeSpan.FromSeconds(10));
            var clock = Stopwatch.StartNew();
            var feed = new CaptureSegmentFeed(capture.Buffer, clock: () => clock.Elapsed);
            capture.Start();

            while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                feed.Pump();
                await Task.Delay(20);
            }

            capture.Stop();

            var vad = feed.VadStats;
            Console.WriteLine($"[mute] 采集：回调 {capture.CallbackCount}，设备字节 {capture.DeviceBytes}，"
                              + $"环形缓冲丢弃 {capture.Buffer.DroppedBytes} 字节");
            Console.WriteLine($"[mute] 切句：取出 {feed.FramesPumped} 帧，切出 {feed.SegmentsIngested} 段；"
                              + $"VAD 静音门限进入 {vad.SilenceGateEpisodes} 次（累计 {vad.SilenceGateDuration.TotalSeconds:F2}s）");

            Console.WriteLine();
            if (capture.CallbackCount == 0)
            {
                Console.WriteLine("[mute] 结论：系统静音时环回采集**停止回调** → 不会切段，也不会产生字幕。");
            }
            else if (feed.SegmentsIngested == 0)
            {
                Console.WriteLine("[mute] 结论：系统静音时环回**仍有回调**，但没有切出段 → 不会产生字幕（采集到的是静音）。");
            }
            else
            {
                Console.WriteLine("[mute] 结论：系统静音时环回仍切出了段 → 静音前/端点音量之外的音频仍可被采集，字幕可能继续产生。");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[mute] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            capture?.Dispose();
            device.AudioEndpointVolume.Mute = originalMute;
            Console.WriteLine($"[mute] 已恢复静音={device.AudioEndpointVolume.Mute}（原值 {originalMute}）");
        }
    }
}
