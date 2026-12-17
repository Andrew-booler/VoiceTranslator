using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>音源（D-01）：整机系统混音、麦克风与指定应用（FR-106，M4）；同会话不可切换（FR-103）。</summary>
internal enum AudioInputSource
{
    SystemMix,
    Microphone,

    /// <summary>指定应用的进程级环回；设备名由目标进程决定，见 <see cref="ProcessLoopbackCapture"/>。</summary>
    Application,
}

/// <summary>
/// WASAPI 采集入口（docs/音频链路设计.md §1～§3）：默认设备或指定设备、共享模式、环回或麦克风，
/// 采集回调内完成格式转换并写入统一格式的环形缓冲，不上报阻塞。切句线程从 <see cref="Buffer"/> 取数据。
/// 指定应用音源走 <see cref="ProcessLoopbackCapture"/>，不经过本类。
/// </summary>
internal sealed class WasapiSpeechCapture : ISpeechCapture
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDevice _device;
    private readonly WasapiRecorder _recorder;
    private readonly SpeechPcmConverter _converter;
    private readonly PcmRingBuffer _buffer;
    private long _callbacks;
    private long _deviceBytes;
    private long _lastSignalTicks;
    private long _startedTicks;
    private const float SignalThreshold = 0.002f;
    private Exception? _error;
    private bool _started;

    /// <param name="source">音源类型，同会话不可切换（FR-103）。</param>
    /// <param name="deviceName">设备友好名；为空时跟随系统默认设备（FR-104）。</param>
    /// <param name="bufferDuration">环形缓冲时长，文档默认 30 秒（§3）。</param>
    public WasapiSpeechCapture(AudioInputSource source, string? deviceName, TimeSpan bufferDuration)
    {
        if (source == AudioInputSource.Application)
        {
            throw new ArgumentException("指定应用音源请使用 ProcessLoopbackCapture。", nameof(source));
        }

        _enumerator = new MMDeviceEnumerator();
        _device = ResolveDevice(source, deviceName);

        var builder = new WasapiRecorderBuilder().WithDevice(_device).WithSharedMode();
        if (source == AudioInputSource.SystemMix)
        {
            builder = builder.WithLoopbackCapture();
        }

        _recorder = builder.Build();
        DeviceName = _device.FriendlyName;
        DeviceFormat = _recorder.WaveFormat;

        _converter = new SpeechPcmConverter(DeviceFormat);
        var capacity = (int)(bufferDuration.TotalSeconds * PcmFormat.Speech16kMono.BytesPerSecond);
        _buffer = new PcmRingBuffer(Math.Max(capacity, PcmFormat.Speech16kMono.BytesPerSecond));

        _recorder.DataAvailable += (buffer, _, _, _) => OnDataAvailable(buffer);
        _recorder.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null)
            {
                Interlocked.CompareExchange(ref _error, e.Exception, null);
            }
        };
    }

    /// <summary>实际采集设备（跟随默认设备时为当时解析到的设备）。</summary>
    public string DeviceName { get; }

    /// <summary>设备原始采集格式；统一格式的转换在 <see cref="SpeechPcmConverter"/> 内完成。</summary>
    public WaveFormat DeviceFormat { get; }

    /// <summary>统一格式（16kHz / 单声道 / 16bit）的环形缓冲，切句线程从这里取音频。</summary>
    public PcmRingBuffer Buffer => _buffer;

    /// <summary>采集回调次数。</summary>
    public long CallbackCount => Interlocked.Read(ref _callbacks);

    /// <summary>收到的设备格式原始字节数。</summary>
    public long DeviceBytes => Interlocked.Read(ref _deviceBytes);

    /// <summary>采集停止时的异常；正常停止为 null。</summary>
    public Exception? Error => _error;

    /// <summary>距最近一次检测到有效信号的时长（FR-105）；采集未启动时从启动时刻算起。</summary>
    public TimeSpan SilentFor
    {
        get
        {
            var since = Math.Max(Interlocked.Read(ref _lastSignalTicks), Interlocked.Read(ref _startedTicks));
            return TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - since));
        }
    }

    /// <summary>
    /// 系统混音音源时输出端点是否静音（FR-105 兜底提示用）；麦克风或读取失败返回 null。
    /// 环回采集在端点静音时是否仍有回调/音频，由 <c>--verify-mute</c> 取证，不能只凭本属性推断。
    /// </summary>
    public bool? SystemMuted
    {
        get
        {
            try
            {
                return _device.AudioEndpointVolume.Mute;
            }
            catch (Exception)
            {
                // 某些虚拟/断开设备不暴露端点音量，视为未知，不影响会话。
                return null;
            }
        }
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        var now = Environment.TickCount64;
        Interlocked.Exchange(ref _lastSignalTicks, now);
        Interlocked.Exchange(ref _startedTicks, now);
        _recorder.StartRecording();
        _started = true;
    }

    public void Stop()
    {
        if (!_started)
        {
            return;
        }

        _recorder.StopRecording();
        _started = false;
    }

    public void Dispose()
    {
        Stop();
        _recorder.Dispose();
        _device.Dispose();
        _enumerator.Dispose();
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer)
    {
        Interlocked.Increment(ref _callbacks);
        Interlocked.Add(ref _deviceBytes, buffer.Length);

        if (buffer.IsEmpty)
        {
            return;
        }

        if (Peak(buffer) > SignalThreshold)
        {
            Interlocked.Exchange(ref _lastSignalTicks, Environment.TickCount64);
        }

        try
        {
            _converter.Push(buffer, _buffer);
        }
        catch (Exception ex)
        {
            // 采集回调里不能让异常逃逸（会终止 WASAPI 线程），只记录首个错误。
            Interlocked.CompareExchange(ref _error, ex, null);
        }
    }

    /// <summary>设备格式样本的峰值（每 8 个样本取一个，够用且便宜），用于 FR-105 的「有回调但长时间静音」判定。</summary>
    private float Peak(ReadOnlySpan<byte> buffer)
    {
        var isFloat = DeviceFormat.Encoding == WaveFormatEncoding.IeeeFloat
                      || (DeviceFormat.Encoding == WaveFormatEncoding.Extensible && DeviceFormat.BitsPerSample == 32);
        var bytesPerSample = DeviceFormat.BitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            return 0;
        }

        var peak = 0f;
        for (var offset = 0; offset + bytesPerSample <= buffer.Length; offset += bytesPerSample * 8)
        {
            var value = isFloat && bytesPerSample == 4
                ? Math.Abs(BitConverter.ToSingle(buffer.Slice(offset)))
                : Math.Abs(BitConverter.ToInt16(buffer.Slice(offset)) / 32768f);
            if (value > peak)
            {
                peak = value;
            }
        }

        return peak;
    }

    private MMDevice ResolveDevice(AudioInputSource source, string? deviceName)
    {
        var flow = source == AudioInputSource.SystemMix ? DataFlow.Render : DataFlow.Capture;

        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            MMDevice? matched = null;
            foreach (var device in _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                if (matched is null && string.Equals(device.FriendlyName, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    matched = device;
                    continue;
                }

                device.Dispose();
            }

            if (matched is not null)
            {
                return matched;
            }

            Console.WriteLine($"[capture] 未找到设备「{deviceName}」，回退到系统默认设备。");
        }

        return _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
    }
}
