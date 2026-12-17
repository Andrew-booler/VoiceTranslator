using NAudio.CoreAudioApi;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// Q-06 的「播报时压低/静音原声」：在有译文播放时临时降低默认输出端点的音量或静音，段间空闲后恢复。
///
/// 重要代价（docs/界面交互设计.md §4、docs/音频链路设计.md §5）：系统混音音源采集的是**端点混音输出**，
/// 压低/静音端点会同步压低环回采集到的原声电平（M3-4 已实测：端点静音时环回仍有回调但采集到静音），
/// 因此开启后该时段的识别可能漏段。默认关闭，是否启用由用户在设置里选择。
/// </summary>
internal sealed class SystemAudioDucker : IDisposable
{
    /// <summary>压低档位：原音量的 25%（约 -12dB）。</summary>
    public const float DuckScale = 0.25f;

    private readonly object _sync = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDevice? _device;
    private readonly bool _mute;
    private readonly Timer _restoreTimer;

    private float _savedVolume;
    private bool _savedMute;
    private int _active;
    private bool _applied;
    private bool _disposed;

    /// <param name="mode">duck（压低）或 mute（静音）；off 不应构造本类。</param>
    public SystemAudioDucker(string mode)
    {
        _mute = string.Equals(mode, "mute", StringComparison.OrdinalIgnoreCase);

        try
        {
            _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch (Exception)
        {
            // 没有输出端点时保持空实现，不影响会话。
            _device = null;
        }

        _restoreTimer = new Timer(_ => Restore(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>有译文开始播放：首次进入时应用压低/静音。</summary>
    public void Enter()
    {
        lock (_sync)
        {
            _active++;
            if (_applied || _disposed || _device is null)
            {
                return;
            }

            try
            {
                var volume = _device.AudioEndpointVolume;
                _savedVolume = volume.MasterVolumeLevelScalar;
                _savedMute = volume.Mute;

                if (_mute)
                {
                    volume.Mute = true;
                }
                else
                {
                    volume.MasterVolumeLevelScalar = Math.Clamp(_savedVolume * DuckScale, 0.02f, 1f);
                }

                _applied = true;
            }
            catch (Exception)
            {
                // 端点被占用或设备已切换：放弃本次压低，不中断会话。
            }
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

            if (_active > 0 || !_applied || _disposed)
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
        _device?.Dispose();
        _enumerator.Dispose();
    }

    private void Restore() => Restore(force: false);

    private void Restore(bool force)
    {
        lock (_sync)
        {
            if (!_applied)
            {
                return;
            }

            if (!force && _active > 0)
            {
                return;
            }

            try
            {
                if (_device is not null)
                {
                    var volume = _device.AudioEndpointVolume;
                    volume.MasterVolumeLevelScalar = _savedVolume;
                    volume.Mute = _savedMute;
                }
            }
            catch (Exception)
            {
                // 恢复失败只影响音量，不抛给会话线程。
            }

            _applied = false;
        }
    }
}
