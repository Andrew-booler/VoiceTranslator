using System.Diagnostics;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// Q-06 的「播报时压低/静音原声」：在有译文播放时压低或静音**原声所在的音频会话**，段间空闲后恢复。
///
/// 为什么按音频会话而不是按输出端点（2026-12-18 修订，见 docs/问题复盘与预防.md P-03）：
/// ① 端点级压低/静音会把本应用正在播的译文一起压掉/静音，用户听不到译文；
/// ② 指定应用音源（进程环回）下原声只存在于目标应用的会话里，改端点对它没有任何作用，
///    bcec008 发布包实测「音源=app + 原声处理=mute」时原声完全没被静音。
/// 因此作用对象由 <see cref="AudioOutputConfiguration.ResolveDuckTarget"/> 决定：
/// 系统混音压/静音除本应用外的其它会话，指定应用压/静音目标应用（含同名子进程）的会话。
///
/// 代价（docs/音频链路设计.md §5）：被压/静音期间的音频同时不再进入采集（系统混音与进程环回都是
/// 采集音量处理之后的样本），该时段可能漏识别；默认关闭，是否启用由用户在设置里选择。
/// </summary>
internal sealed class OriginalAudioDucker : IDisposable
{
    /// <summary>压低档位：原音量的 25%（约 -12dB）。</summary>
    public const float DuckScale = 0.25f;

    private readonly object _sync = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly AudioDuckTarget _target;
    private readonly int? _targetProcessId;
    private readonly string? _targetProcessName;
    private readonly bool _mute;
    private readonly Timer _restoreTimer;

    /// <summary>已改动的会话及其原值，恢复时逐个写回。</summary>
    private readonly List<AppliedSession> _applied = new();

    private int _active;
    private bool _disposed;

    /// <param name="mode">duck（压低）或 mute（静音）；off 不应构造本类。</param>
    /// <param name="target">作用对象：其它应用会话 / 目标应用会话；<see cref="AudioDuckTarget.None"/> 不应构造。</param>
    /// <param name="targetProcessId">指定应用音源时目标进程 id。</param>
    /// <param name="targetProcessName">指定应用音源时目标进程名（含 .exe，用于覆盖同名子进程）。</param>
    public OriginalAudioDucker(
        string mode,
        AudioDuckTarget target,
        int? targetProcessId = null,
        string? targetProcessName = null)
    {
        if (target == AudioDuckTarget.None)
        {
            throw new ArgumentOutOfRangeException(nameof(target), target, "off 档不应构造原声处理器。");
        }

        _mute = string.Equals(mode, "mute", StringComparison.OrdinalIgnoreCase);
        _target = target;
        _targetProcessId = targetProcessId;
        _targetProcessName = StripExe(targetProcessName);
        _restoreTimer = new Timer(_ => Restore(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>当前作用对象的描述（写进会话开始日志，便于事后对齐取证）。</summary>
    public string ScopeDescription => _target == AudioDuckTarget.TargetApplication
        ? $"目标应用音频会话（{_targetProcessName ?? "?"}，pid {_targetProcessId?.ToString() ?? "?"}）"
        : "其它应用音频会话（不含本应用）";

    /// <summary>有译文开始播放：首次进入时应用压低/静音，并补上播放期间新出现的会话。</summary>
    public void Enter()
    {
        lock (_sync)
        {
            _active++;
            if (_disposed)
            {
                return;
            }

            ApplyNewSessions();
        }
    }

    /// <summary>译文播放结束：最后一个段结束 500ms 后恢复（避免段间抖动）。</summary>
    public void Exit()
    {
        lock (_sync)
        {
            if (_active > 0)
            {
                _active--;
            }

            if (_active > 0 || _disposed)
            {
                return;
            }

            _restoreTimer.Change(500, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _restoreTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        _restoreTimer.Dispose();
        Restore(force: true);
        _enumerator.Dispose();
    }

    private void Restore() => Restore(force: false);

    private void Restore(bool force)
    {
        lock (_sync)
        {
            if (_applied.Count == 0)
            {
                return;
            }

            if (!force && _active > 0)
            {
                return;
            }

            foreach (var applied in _applied)
            {
                try
                {
                    applied.Volume.Volume = applied.SavedVolume;
                    applied.Volume.Mute = applied.SavedMute;
                }
                catch (Exception)
                {
                    // 会话已结束（应用退出/设备切换）：没有可恢复的对象，忽略。
                }

                applied.Dispose();
            }

            RuntimeLog.Info(
                LogArea.Playback,
                $"原声处理恢复：{ScopeDescription} 共 {_applied.Count} 个音频会话已写回原音量/静音。");
            _applied.Clear();
        }
    }

    /// <summary>枚举默认输出端点上的会话，给尚未处理且匹配作用对象的会话写压低/静音值。</summary>
    private void ApplyNewSessions()
    {
        MMDevice? device = null;
        try
        {
            device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            var appliedNow = 0;

            for (var index = 0; index < sessions.Count; index++)
            {
                var control = sessions[index];
                try
                {
                    if (!Matches(control))
                    {
                        control.Dispose();
                        continue;
                    }

                    var volume = control.SimpleAudioVolume;
                    var savedVolume = volume.Volume;
                    var savedMute = volume.Mute;
                    if (_mute)
                    {
                        volume.Mute = true;
                    }
                    else
                    {
                        volume.Volume = Math.Clamp(savedVolume * DuckScale, 0.02f, 1f);
                    }

                    _applied.Add(new AppliedSession(control, volume, savedVolume, savedMute));
                    appliedNow++;
                }
                catch (Exception)
                {
                    // 会话在枚举期间结束或不支持 ISimpleAudioVolume：跳过，不影响会话。
                    control.Dispose();
                }
            }

            if (appliedNow == 0)
            {
                return;
            }

            RuntimeLog.Debug(
                LogArea.Playback,
                $"原声处理（{(_mute ? "mute" : "duck")}）作用于 {ScopeDescription}：本次命中 {appliedNow} 个会话，"
                + $"累计 {_applied.Count} 个。");
        }
        catch (Exception ex)
        {
            // 没有输出设备或会话枚举失败：不中断会话，只记一次原因。
            RuntimeLog.Warn(LogArea.Playback, $"原声处理未能作用到 {ScopeDescription}：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            device?.Dispose();
        }
    }

    private bool Matches(AudioSessionControl control)
    {
        var processId = (int)control.GetProcessID;
        // 本应用自己的会话（正在播的译文）永远不动：否则等于把译文也静音/压低。
        if (processId == Environment.ProcessId)
        {
            return false;
        }

        if (_target == AudioDuckTarget.OtherApplications)
        {
            return true;
        }

        if (_targetProcessId is { } targetId && processId == targetId)
        {
            return true;
        }

        if (_targetProcessName is null || processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return string.Equals(process.ProcessName, _targetProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // 进程已退出或无权访问：不匹配。
            return false;
        }
    }

    private static string? StripExe(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? null
            : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    /// <summary>一个已改动的会话：保留控制对象与 SimpleAudioVolume，恢复时写回原值并释放。</summary>
    private sealed class AppliedSession : IDisposable
    {
        public AppliedSession(AudioSessionControl control, SimpleAudioVolume volume, float savedVolume, bool savedMute)
        {
            Control = control;
            Volume = volume;
            SavedVolume = savedVolume;
            SavedMute = savedMute;
        }

        public AudioSessionControl Control { get; }

        public SimpleAudioVolume Volume { get; }

        public float SavedVolume { get; }

        public bool SavedMute { get; }

        public void Dispose() => Control.Dispose();
    }
}
