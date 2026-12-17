using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// 把 Core 统一格式的 PCM 播到 WASAPI 输出设备（docs/音频链路设计.md §5、§7）：
/// 首帧写入设备即视为「送入输出设备」，作为 SL 的终点（需求 §2）。
/// 音量与静音立即生效（FR-403）：增益在 16bit → 设备格式转换时施加，静音等价于增益 0，仍照常出帧；
/// 空闲超过 <see cref="IdleTimeout"/> 释放设备，下次写入时按需重建（设备被别的程序独占 / 休眠后自愈）。
/// 既可由 <see cref="PlaybackPump"/> 按帧调用 <see cref="Write"/>（M2-5 起的正式播放路径），
/// 也可由诊断入口整段 <see cref="Enqueue"/>（合成音、计时探针）。
/// </summary>
internal sealed class WasapiPcmPlayer : IDisposable, IPlaybackSink, IAudioOutputLatency
{
    /// <summary>空闲释放设备的默认时长（30s）：既能让出被独占的设备，又不至于每段都重建连接。</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>共享模式设备缓冲（创建 <see cref="WasapiPlayer"/> 时以 100ms 延迟构建），即写入到出声的固定延迟。</summary>
    public static readonly TimeSpan DefaultOutputLatency = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public TimeSpan OutputLatency => DefaultOutputLatency;

    private readonly object _sync = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly TimeSpan _idleTimeout;
    private readonly OutputChannelBias _bias;
    private readonly Timer _idleTimer;

    private DeviceSession? _session;
    private double _volume;
    private bool _mute;
    private bool _disposed;
    private long _lastWriteTicks;
    private int _reopenCount;
    private string _deviceName = "（设备未打开）";
    private WaveFormat _mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

    /// <param name="idleTimeout">空闲多久释放设备；为 null 时取 <see cref="DefaultIdleTimeout"/>。</param>
    /// <param name="volume">初始音量，范围 0～1（FR-403）。</param>
    /// <param name="mute">初始静音状态（FR-403）。</param>
    /// <param name="bias">播报声道偏置（off/left/right）；设备不足双声道时自动降级。</param>
    public WasapiPcmPlayer(TimeSpan? idleTimeout = null, double volume = 1.0, bool mute = false, OutputChannelBias bias = OutputChannelBias.None)
    {
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        if (_idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), _idleTimeout, "空闲释放时长必须大于 0。");
        }

        _volume = Clamp(volume);
        _mute = mute;
        _bias = bias;
        _lastWriteTicks = Environment.TickCount64;

        lock (_sync)
        {
            _session = OpenSessionLocked();
        }

        // 检查周期取空闲时长的 1/5（且不短于 50ms）：释放时机误差不超过 20%。
        var period = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(50).Ticks, _idleTimeout.Ticks / 5));
        _idleTimer = new Timer(_ => ReleaseIfIdle(), null, period, period);
    }

    /// <summary>释放设备的空闲时长（诊断入口用来缩短取证等待）。</summary>
    public TimeSpan IdleTimeout => _idleTimeout;

    /// <summary>当前输出设备名；设备释放后仍返回上次打开的设备名，便于日志对齐。</summary>
    public string DeviceName
    {
        get
        {
            lock (_sync)
            {
                return _deviceName;
            }
        }
    }

    /// <summary>设备混音格式；设备释放后返回上次的格式。</summary>
    public WaveFormat MixFormat
    {
        get
        {
            lock (_sync)
            {
                return _mixFormat;
            }
        }
    }

    /// <summary>播报声道偏置方向（off/left/right）。</summary>
    public OutputChannelBias ChannelBias => _bias;

    /// <summary>设备不足双声道，偏置已降级为正常输出（界面据此提示）。</summary>
    public bool IsBiasDegraded
    {
        get
        {
            lock (_sync)
            {
                return ChannelBiasRules.IsDegraded(_bias, _mixFormat.Channels);
            }
        }
    }

    /// <summary>播放音量，0～1，立即生效（已进入设备缓冲的音频不受影响）。</summary>
    public double Volume
    {
        get
        {
            lock (_sync)
            {
                return _volume;
            }
        }

        set
        {
            lock (_sync)
            {
                _volume = Clamp(value);
            }
        }
    }

    /// <summary>静音开关，立即生效：静音时仍按帧推进，只写静音（不打断播放队列）。</summary>
    public bool Mute
    {
        get
        {
            lock (_sync)
            {
                return _mute;
            }
        }

        set
        {
            lock (_sync)
            {
                _mute = value;
            }
        }
    }

    /// <summary>设备是否已被空闲释放（下次写入会自动重建）。</summary>
    public bool IsReleased
    {
        get
        {
            lock (_sync)
            {
                return _session is null;
            }
        }
    }

    /// <summary>空闲释放后按需重建设备的次数（诊断取证口径）。</summary>
    public int ReopenCount
    {
        get
        {
            lock (_sync)
            {
                return _reopenCount;
            }
        }
    }

    public void Enqueue(ReadOnlyMemory<byte> pcm) => Write(pcm.Span);

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            try
            {
                WriteLocked(pcm);
            }
            catch (Exception) when (!_disposed)
            {
                // 默认设备被拔掉/切换后写入会失败：释放旧会话，按新默认设备重建一次再试。
                ReleaseSessionLocked();
                try
                {
                    WriteLocked(pcm);
                }
                catch (Exception)
                {
                    // 设备仍未就绪：丢弃本帧，下次写入再试，不中断会话（R-04）。
                }
            }
        }
    }

    /// <summary>默认输出设备变化后释放设备，下一次写入按新默认设备重建（R-04）。</summary>
    public void ResetDevice()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            ReleaseSessionLocked();
        }
    }

    private void WriteLocked(ReadOnlySpan<byte> pcm)
    {
        if (_session is null)
        {
            _session = OpenSessionLocked();
            _reopenCount++;
        }

        var session = _session;
        var converted = PcmConverter.ToDeviceFormat(pcm, session.MixFormat, _mute ? 0 : _volume, _bias);
        session.Buffer.AddSamples(converted, 0, converted.Length);

        if (!session.Started)
        {
            session.Player.Play();
            session.Started = true;
        }

        _lastWriteTicks = Environment.TickCount64;
    }

    public bool IsDrained
    {
        get
        {
            lock (_sync)
            {
                // 设备已释放说明缓冲已随设备一起丢弃，等价于排空。
                return _session is null || _session.Buffer.BufferedBytes == 0;
            }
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
        }

        _idleTimer.Dispose();

        lock (_sync)
        {
            ReleaseSessionLocked();
        }

        _enumerator.Dispose();
    }

    private DeviceSession OpenSessionLocked()
    {
        var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            using var client = device.CreateAudioClient();
            var mixFormat = client.MixFormat;

            var buffer = new BufferedWaveProvider(mixFormat) { DiscardOnBufferOverflow = true };
            var player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().WithLatency(100).Build();

            try
            {
                player.Init(buffer);
            }
            catch
            {
                player.Dispose();
                throw;
            }

            _deviceName = device.FriendlyName;
            _mixFormat = mixFormat;
            return new DeviceSession(device, player, buffer, mixFormat);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private void ReleaseIfIdle()
    {
        lock (_sync)
        {
            if (_disposed || _session is null)
            {
                return;
            }

            if (Environment.TickCount64 - _lastWriteTicks < _idleTimeout.TotalMilliseconds)
            {
                return;
            }

            ReleaseSessionLocked();
        }
    }

    private void ReleaseSessionLocked()
    {
        var session = _session;
        _session = null;
        session?.Dispose();
    }

    private static double Clamp(double volume) => double.IsNaN(volume) ? 1.0 : Math.Clamp(volume, 0, 1);

    /// <summary>一次设备会话：设备、播放器与缓冲；空闲释放与重建以整个会话为单位。</summary>
    private sealed class DeviceSession(MMDevice device, WasapiPlayer player, BufferedWaveProvider buffer, WaveFormat mixFormat)
        : IDisposable
    {
        public MMDevice Device { get; } = device;

        public WasapiPlayer Player { get; } = player;

        public BufferedWaveProvider Buffer { get; } = buffer;

        public WaveFormat MixFormat { get; } = mixFormat;

        public bool Started { get; set; }

        public void Dispose()
        {
            if (Started)
            {
                Player.Stop();
                Started = false;
            }

            Player.Dispose();
            Device.Dispose();
        }
    }
}
