using System.Buffers.Binary;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 「播报时原声处理」取证（Q-06，`--verify-duck [duck|mute] [--app 进程名|pid]`）：
/// 走生产决策 <see cref="AudioOutputConfiguration.ResolveDuckTarget"/> 得出作用对象，
/// 再用生产的 <see cref="OriginalAudioDucker"/> 实际压低/静音，并在改前/改中/改后三次采样：
/// ① 默认输出端点的音量与静音；② 端点上的每个音频会话（pid、进程名、音量、静音）。
///
/// 预期（2026-12-18 修订后）：指定应用音源只改目标应用（含同名子进程）的会话；
/// 系统混音只改其它应用的会话；**本应用自己的会话与端点音量都不变**；退出后全部写回原值。
/// </summary>
internal static class DuckCheck
{
    public static int Run(string[] args)
    {
        var mode = args.Skip(1).FirstOrDefault(a =>
            a.Equals("duck", StringComparison.OrdinalIgnoreCase) || a.Equals("mute", StringComparison.OrdinalIgnoreCase)) ?? "mute";
        var appTarget = ParseAppArg(args);
        var inputSource = appTarget is null ? "system" : "app";

        var target = AudioOutputConfiguration.ResolveDuckTarget(inputSource, speak: true, mode);
        Console.WriteLine($"[duck] 原声处理取证：音源={inputSource}，档位={mode}，作用对象={target}"
                          + $"（由 AudioOutputConfiguration.ResolveDuckTarget 求值）");
        if (target == AudioDuckTarget.None)
        {
            Console.WriteLine("[duck] 结果：FAIL - 决策结果为不处理，无法取证（检查档位参数）。");
            return 1;
        }

        (int ProcessId, string Name)? resolved = null;
        if (appTarget is not null)
        {
            try
            {
                resolved = ProcessLoopbackCapture.ResolveTarget(appTarget);
                Console.WriteLine($"[duck] 目标应用：{resolved.Value.Name}（pid {resolved.Value.ProcessId}）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[duck] 结果：FAIL - 目标应用解析失败：{ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        try
        {
            using var player = new WasapiPcmPlayer();
            // 先让本应用产生一个音频会话（播出一段提示音），用来验证「不会把本应用也静音」。
            player.Enqueue(CreateTone(TimeSpan.FromSeconds(2)));
            Thread.Sleep(300);

            var before = Snapshot();
            Report("改前", before);

            using var ducker = new OriginalAudioDucker(mode, target, resolved?.ProcessId, resolved?.Name);
            ducker.Enter();
            Thread.Sleep(400);
            var during = Snapshot();
            Report("改中", during);

            ducker.Exit();
            Thread.Sleep(1100); // 段间恢复延迟 500ms + 余量
            var after = Snapshot();
            Report("改后", after);

            return Verdict(mode, target, resolved, before, during, after);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[duck] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int Verdict(
        string mode,
        AudioDuckTarget target,
        (int ProcessId, string Name)? resolved,
        ProbeSnapshot before,
        ProbeSnapshot during,
        ProbeSnapshot after)
    {
        var problems = new List<string>();
        var scale = OriginalAudioDucker.DuckScale;

        if (Math.Abs(during.EndpointVolume - before.EndpointVolume) > 1e-4 || during.EndpointMute != before.EndpointMute)
        {
            problems.Add($"端点音量/静音被改动（{before.EndpointVolume:F2}/{before.EndpointMute} → "
                         + $"{during.EndpointVolume:F2}/{during.EndpointMute}），不应作用到端点");
        }

        var own = during.Sessions.Where(session => session.ProcessId == Environment.ProcessId).ToList();
        if (own.Count > 0 && own.Any(session => session.Mute || session.Volume < 0.99))
        {
            problems.Add("本应用自己的音频会话被压低/静音（应排除，否则译文听不到）");
        }

        var matched = during.Sessions.Where(session => IsTarget(session, target, resolved)).ToList();
        if (matched.Count == 0)
        {
            problems.Add("没有命中任何目标会话（目标应用当前没有音频会话，或作用对象判定错误）");
        }

        foreach (var session in matched)
        {
            var old = before.Sessions.FirstOrDefault(item => item.SessionId == session.SessionId);
            if (mode.Equals("mute", StringComparison.OrdinalIgnoreCase))
            {
                if (!session.Mute)
                {
                    problems.Add($"会话 {session.Describe()} 未被静音");
                }
            }
            else if (old is { } previous && session.Volume > previous.Volume * scale + 0.01f)
            {
                problems.Add($"会话 {session.Describe()} 未被压低（{previous.Volume:F2} → {session.Volume:F2}）");
            }
        }

        if (!Restored(after, before))
        {
            problems.Add("恢复后与改前不一致（音量/静音未写回）");
        }

        Console.WriteLine();
        Console.WriteLine($"[duck] 命中会话 {matched.Count} 个，本应用会话 {own.Count} 个，端点 {before.EndpointVolume:F2}→"
                          + $"{during.EndpointVolume:F2}→{after.EndpointVolume:F2}；恢复一致={Restored(after, before)}");
        if (problems.Count == 0)
        {
            Console.WriteLine("[duck] 结果：PASS（按音频会话作用、排除本应用与端点、退出后写回原值）");
            return 0;
        }

        Console.WriteLine($"[duck] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    /// <summary>恢复判定：端点音量/静音与每个会话的音量/静音都回到改前值（会话集合可能增减，按 id 比对）。</summary>
    private static bool Restored(ProbeSnapshot after, ProbeSnapshot before)
    {
        if (Math.Abs(after.EndpointVolume - before.EndpointVolume) > 1e-4 || after.EndpointMute != before.EndpointMute)
        {
            return false;
        }

        foreach (var previous in before.Sessions)
        {
            var current = after.Sessions.FirstOrDefault(item => item.SessionId == previous.SessionId);
            if (current == default)
            {
                // 会话已结束：不影响判定。
                continue;
            }

            if (Math.Abs(current.Volume - previous.Volume) > 0.01f || current.Mute != previous.Mute)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTarget(SessionSnapshot session, AudioDuckTarget target, (int ProcessId, string Name)? resolved)
    {
        if (target == AudioDuckTarget.OtherApplications)
        {
            return session.ProcessId != Environment.ProcessId && session.IsOtherApplication;
        }

        if (resolved is not { } app)
        {
            return false;
        }

        return session.ProcessId == app.ProcessId
               || string.Equals(
                   session.ProcessName,
                   app.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app.Name[..^4] : app.Name,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static ProbeSnapshot Snapshot()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var volume = device.AudioEndpointVolume;
        var sessions = new List<SessionSnapshot>();
        var manager = device.AudioSessionManager;
        manager.RefreshSessions();
        var collection = manager.Sessions;

        for (var index = 0; index < collection.Count; index++)
        {
            var control = collection[index];
            try
            {
                var processId = (int)control.GetProcessID;
                var name = string.Empty;
                try
                {
                    using var process = Process.GetProcessById(processId);
                    name = process.ProcessName;
                }
                catch (Exception)
                {
                    name = processId == 0 ? "（系统声音）" : "（进程不可访问）";
                }

                var simple = control.SimpleAudioVolume;
                sessions.Add(new SessionSnapshot(
                    control.GetSessionIdentifier,
                    processId,
                    name,
                    simple.Volume,
                    simple.Mute,
                    processId != Environment.ProcessId));
            }
            catch (Exception)
            {
                // 会话在采样期间结束：跳过。
            }
            finally
            {
                control.Dispose();
            }
        }

        sessions.Sort((left, right) => string.CompareOrdinal(left.SessionId, right.SessionId));
        return new ProbeSnapshot(volume.MasterVolumeLevelScalar, volume.Mute, sessions);
    }

    private static void Report(string stage, ProbeSnapshot snapshot)
    {
        Console.WriteLine($"[duck] {stage}：端点 {snapshot.EndpointVolume:F2}（静音={snapshot.EndpointMute}），会话 {snapshot.Sessions.Count} 个");
        foreach (var session in snapshot.Sessions)
        {
            var tag = session.ProcessId == Environment.ProcessId ? "本应用" : session.IsOtherApplication ? "其它应用" : "系统";
            Console.WriteLine($"[duck]    {stage}｜{tag}｜pid {session.ProcessId}￨{session.ProcessName}｜音量 {session.Volume:F2}｜静音={session.Mute}");
        }
    }

    /// <summary>解析 <c>--app &lt;进程名|pid|self&gt;</c>。</summary>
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

    private readonly record struct SessionSnapshot(
        string SessionId,
        int ProcessId,
        string ProcessName,
        float Volume,
        bool Mute,
        bool IsOtherApplication)
    {
        public string Describe() => $"{ProcessName}(pid {ProcessId})";
    }

    private readonly record struct ProbeSnapshot(
        float EndpointVolume,
        bool EndpointMute,
        IReadOnlyList<SessionSnapshot> Sessions);
}
