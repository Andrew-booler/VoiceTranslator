using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>采集源的最小契约：系统混音/麦克风与指定应用音源共用（FR-106、D-13）。</summary>
internal interface ISpeechCapture : IDisposable
{
    /// <summary>实际采集源名称（设备名，或指定应用的进程名 + pid）。</summary>
    string DeviceName { get; }

    /// <summary>原始采集格式；统一格式的转换在 <see cref="SpeechPcmConverter"/> 内完成。</summary>
    WaveFormat DeviceFormat { get; }

    /// <summary>统一格式（16kHz / 单声道 / 16bit）的环形缓冲。</summary>
    PcmRingBuffer Buffer { get; }

    long CallbackCount { get; }

    long DeviceBytes { get; }

    Exception? Error { get; }

    /// <summary>系统混音音源时输出端点是否静音；麦克风与指定应用音源返回 null。</summary>
    bool? SystemMuted { get; }

    /// <summary>距最近一次检测到有效信号的时长（FR-105），用于「有回调但长时间静音」判定。</summary>
    TimeSpan SilentFor { get; }

    void Start();

    void Stop();
}

/// <summary>
/// 指定应用的进程级环回采集（FR-106，Windows 10 2004+）：通过
/// <c>ActivateAudioInterfaceAsync</c> + <c>AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK</c> 打开虚拟设备
/// <c>VAD\Process_Loopback</c>，只捕获目标进程树的音频（含其子进程），不受系统混音里其它声音干扰。
///
/// 与设备级环回的差别：进程环回**必须**显式给出 WAVEFORMATEX（不能传 null 让系统用混音格式），
/// 因此这里固定请求 48kHz / 双声道 / 16bit，并打开 <c>AUTOCONVERTPCM | SRC_DEFAULT_QUALITY</c> 让系统转换；
/// 数据由事件驱动的独立线程拉取，回调内只做格式转换与写环形缓冲。
/// </summary>
internal sealed class ProcessLoopbackCapture : ISpeechCapture
{
    private const int ShareModeShared = 0;
    private const int StreamFlagsLoopback = 0x00020000;
    private const int StreamFlagsEventCallback = 0x00040000;
    private const int StreamFlagsAutoConvertPcm = unchecked((int)0x80000000);
    private const int StreamFlagsSrcDefaultQuality = 0x08000000;
    private const int FramesFlagSilent = 0x2;

    // AUDCLNT_E_DEVICE_INVALIDATED / AUDCLNT_E_SERVICE_NOT_RUNNING：目标进程或音频服务已消失，按错误上报。
    private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private const int AudclntEServiceNotRunning = unchecked((int)0x88890010);

    private readonly int _targetProcessId;
    private readonly string _targetName;
    private readonly SpeechPcmConverter _converter;
    private readonly PcmRingBuffer _buffer;
    private readonly WaveFormat _captureFormat = new(48_000, 16, 2);
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _startSignal = new(false);

    private object? _audioClientObject;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private IntPtr _eventHandle;
    private Thread? _thread;
    private Exception? _activationError;
    private long _callbacks;
    private long _deviceBytes;
    private long _lastSignalTicks;
    private long _startedTicks;
    private const float SignalThreshold = 0.002f;
    private Exception? _error;
    private volatile bool _running;
    private bool _disposed;

    public ProcessLoopbackCapture(int targetProcessId, string targetName, TimeSpan bufferDuration)
    {
        if (targetProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetProcessId), targetProcessId, "目标进程 id 必须大于 0。");
        }

        _targetProcessId = targetProcessId;
        _targetName = targetName;
        DeviceName = $"{targetName}（pid {targetProcessId}，进程环回）";
        DeviceFormat = _captureFormat;
        _converter = new SpeechPcmConverter(_captureFormat);

        var capacity = (int)(bufferDuration.TotalSeconds * PcmFormat.Speech16kMono.BytesPerSecond);
        _buffer = new PcmRingBuffer(Math.Max(capacity, PcmFormat.Speech16kMono.BytesPerSecond));

        // 激活、取服务与拉流必须在同一个 MTA 单元内完成：音频接口不注册跨单元代理，
        // 在 STA 线程激活、工作线程使用会在 QueryInterface 上得到 E_NOINTERFACE。
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "vt-capture-app-loopback",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("进程环回激活超时（10 秒内未完成初始化）。");
        }

        if (_activationError is { } activationError)
        {
            throw new InvalidOperationException(activationError.Message, activationError);
        }
    }

    public string DeviceName { get; }

    public WaveFormat DeviceFormat { get; }

    public PcmRingBuffer Buffer => _buffer;

    public long CallbackCount => Interlocked.Read(ref _callbacks);

    public long DeviceBytes => Interlocked.Read(ref _deviceBytes);

    public Exception? Error => _error;

    /// <summary>进程环回没有可查询的输出端点，恒为 null（FR-105 的静音提示不适用）。</summary>
    public bool? SystemMuted => null;

    /// <summary>距最近一次检测到有效信号的时长（FR-105）：静音帧（SILENT 标志）不计入信号。</summary>
    public TimeSpan SilentFor
    {
        get
        {
            var since = Math.Max(Interlocked.Read(ref _lastSignalTicks), Interlocked.Read(ref _startedTicks));
            return TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - since));
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_running)
        {
            return;
        }

        _running = true;
        _startSignal.Set();
    }

    public void Stop()
    {
        _running = false;
        // 未启动就停止时（或初始化失败后），线程可能停在 _startSignal 上，置位让它走完释放路径。
        _startSignal.Set();
        _thread?.Join(TimeSpan.FromSeconds(3));
        _thread = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _thread?.Join(TimeSpan.FromSeconds(1));
        _thread = null;
        _startSignal.Dispose();
        _ready.Dispose();
    }

    private void Activate()
    {
        var handler = new ActivationHandler();
        var blob = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
        var propVariant = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());

        try
        {
            var parameters = new AudioClientActivationParams
            {
                ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                TargetProcessId = (uint)_targetProcessId,
                ProcessLoopbackMode = 0, // INCLUDE_TARGET_PROCESS_TREE
            };
            Marshal.StructureToPtr(parameters, blob, false);

            var variant = new PropVariantBlob
            {
                VariantType = 65, // VT_BLOB
                BlobSize = (uint)Marshal.SizeOf<AudioClientActivationParams>(),
                BlobData = blob,
            };
            Marshal.StructureToPtr(variant, propVariant, false);

            var iid = typeof(IAudioClient).GUID;
            var hr = ActivateAudioInterfaceAsync(
                "VAD\\Process_Loopback",
                ref iid,
                propVariant,
                handler,
                out var operation);

            if (hr < 0)
            {
                throw new InvalidOperationException($"进程环回激活失败（ActivateAudioInterfaceAsync 0x{hr:X8}）。");
            }

            if (!handler.Completed.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("进程环回激活超时（10 秒内未收到 ActivateCompleted 回调）。");
            }

            var activateOperation = handler.Operation ?? throw new InvalidOperationException("进程环回激活未返回操作对象。");
            hr = activateOperation.GetActivateResult(out var activateResult, out var activated);
            if (hr < 0 || activateResult < 0 || activated == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"进程环回激活失败（hr=0x{hr:X8}，activateResult=0x{activateResult:X8}）：目标进程 {_targetName}({_targetProcessId}) 可能已退出或没有音频会话。");
            }

            _audioClientObject = Marshal.GetObjectForIUnknown(activated);
            _audioClient = (IAudioClient)_audioClientObject;

            hr = InitializeClient();
            if (hr < 0)
            {
                throw new InvalidOperationException($"进程环回初始化失败：0x{hr:X8}（目标进程 {_targetName}）。");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(propVariant);
            handler.Dispose();
        }
    }

    private int InitializeClient()
    {
        _eventHandle = CreateEvent(IntPtr.Zero, false, false, null);
        if (_eventHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException("创建进程环回事件句柄失败。");
        }

        var flags = StreamFlagsLoopback | StreamFlagsEventCallback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality;
        var format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            var waveFormat = new WaveFormatEx
            {
                FormatTag = 1, // WAVE_FORMAT_PCM
                Channels = (ushort)_captureFormat.Channels,
                SamplesPerSecond = (uint)_captureFormat.SampleRate,
                AverageBytesPerSecond = (uint)_captureFormat.AverageBytesPerSecond,
                BlockAlign = (ushort)_captureFormat.BlockAlign,
                BitsPerSample = (ushort)_captureFormat.BitsPerSample,
                ExtraSize = 0,
            };
            Marshal.StructureToPtr(waveFormat, format, false);

            var session = Guid.Empty;
            // 缓冲 200ms：足够吸收调度抖动，又不至于让停止时的残留过长。
            var hr = _audioClient!.Initialize(ShareModeShared, flags, 2_000_000, 0, format, ref session);
            if (hr < 0)
            {
                return hr;
            }

            hr = _audioClient.SetEventHandle(_eventHandle);
            if (hr < 0)
            {
                return hr;
            }

            var captureIid = typeof(IAudioCaptureClient).GUID;
            hr = _audioClient.GetService(ref captureIid, out var service);
            if (hr < 0)
            {
                return hr;
            }

            _captureClient = (IAudioCaptureClient)Marshal.GetObjectForIUnknown(service);
            Marshal.Release(service);
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(format);
        }
    }

    /// <summary>专用 MTA 线程：激活 → 初始化 → 等待启动 → 拉流 → 停止 → 释放 COM 对象。</summary>
    private void ThreadMain()
    {
        try
        {
            Activate();
            InitializeClient();
        }
        catch (Exception ex)
        {
            _activationError = ex;
            _ready.Set();
            ReleaseComObjects();
            return;
        }

        _ready.Set();

        try
        {
            _startSignal.Wait();
            if (!_running || _audioClient is null)
            {
                return;
            }

            var now = Environment.TickCount64;
            Interlocked.Exchange(ref _startedTicks, now);
            Interlocked.Exchange(ref _lastSignalTicks, now);

            var hr = _audioClient.Start();
            if (hr < 0)
            {
                Interlocked.CompareExchange(ref _error, new InvalidOperationException($"启动进程环回失败：0x{hr:X8}。"), null);
                return;
            }

            CaptureLoop();

            _audioClient.Stop();
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _error, ex, null);
        }
        finally
        {
            ReleaseComObjects();
        }
    }

    private void ReleaseComObjects()
    {
        if (_captureClient is not null && Marshal.IsComObject(_captureClient))
        {
            Marshal.ReleaseComObject(_captureClient);
        }

        _captureClient = null;

        if (_audioClientObject is not null && Marshal.IsComObject(_audioClientObject))
        {
            Marshal.ReleaseComObject(_audioClientObject);
        }

        _audioClientObject = null;
        _audioClient = null;

        if (_eventHandle != IntPtr.Zero)
        {
            CloseHandle(_eventHandle);
            _eventHandle = IntPtr.Zero;
        }
    }

    private void CaptureLoop()
    {
        var blockAlign = _captureFormat.BlockAlign;
        while (_running)
        {
            var hadData = false;
            while (true)
            {
                var hr = _captureClient!.GetNextPacketSize(out var packetFrames);
                if (hr < 0 || packetFrames == 0)
                {
                    break;
                }

                hadData = true;
                hr = _captureClient.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                if (hr == AudclntEDeviceInvalidated || hr == AudclntEServiceNotRunning)
                {
                    Interlocked.CompareExchange(ref _error, new InvalidOperationException(
                        $"目标进程 {_targetName}（pid {_targetProcessId}）的音频流已失效，进程环回采集停止。"), null);
                    _running = false;
                    return;
                }

                if (hr < 0)
                {
                    Interlocked.CompareExchange(ref _error, new InvalidOperationException($"读取进程环回数据失败：0x{hr:X8}。"), null);
                    break;
                }

                try
                {
                    if (frames > 0)
                    {
                        var bytes = frames * blockAlign;
                        var payload = new byte[bytes];
                        if (data != IntPtr.Zero && (flags & FramesFlagSilent) == 0)
                        {
                            Marshal.Copy(data, payload, 0, bytes);
                        }

                        Interlocked.Increment(ref _callbacks);
                        Interlocked.Add(ref _deviceBytes, bytes);
                        if ((flags & FramesFlagSilent) == 0 && Peak(payload) > SignalThreshold)
                        {
                            Interlocked.Exchange(ref _lastSignalTicks, Environment.TickCount64);
                        }

                        Push(payload);
                    }
                }
                finally
                {
                    _captureClient.ReleaseBuffer(frames);
                }
            }

            if (!hadData)
            {
                // 没有数据时短暂让出 CPU；不使用事件等待句柄，避免停止时的唤醒竞态。
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>16bit 立体声样本的峰值（每 8 个样本取一个），用于 FR-105 判定。</summary>
    private static float Peak(byte[] payload)
    {
        var peak = 0f;
        for (var offset = 0; offset + 2 <= payload.Length; offset += 16)
        {
            var value = Math.Abs(BitConverter.ToInt16(payload, offset) / 32768f);
            if (value > peak)
            {
                peak = value;
            }
        }

        return peak;
    }

    private void Push(byte[] payload)    {
        try
        {
            _converter.Push(payload, _buffer);
        }
        catch (Exception ex)
        {
            // 采集线程内不能让异常逃逸，只记录首个错误。
            Interlocked.CompareExchange(ref _error, ex, null);
        }
    }

    /// <summary>按进程名或 pid 解析目标进程；找不到时抛出，由调用方给出可读提示。</summary>
    public static (int ProcessId, string Name) ResolveTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("未配置目标应用（audio.input.app），无法使用指定应用音源。", nameof(target));
        }

        var trimmed = target.Trim();

        if (int.TryParse(trimmed, out var pid))
        {
            var process = Process.GetProcessById(pid);
            return (process.Id, process.ProcessName + ".exe");
        }

        var name = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
        var matches = Process.GetProcessesByName(name)
            .Where(static p => p.MainWindowHandle != IntPtr.Zero)
            .OrderByDescending(static p => p.StartTime)
            .ToList();

        if (matches.Count == 0)
        {
            matches = Process.GetProcessesByName(name).ToList();
        }

        if (matches.Count == 0)
        {
            throw new InvalidOperationException($"未找到进程「{target}」，请确认应用正在运行（audio.input.app 可填进程名或 pid）。");
        }

        var match = matches[0];
        return (match.Id, match.ProcessName + ".exe");
    }

    // ---- COM / Win32 ----

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, ref Guid sessionGuid);

        [PreserveSig] int GetBufferSize(out int frameCount);

        [PreserveSig] int GetStreamLatency(out long latency);

        [PreserveSig] int GetCurrentPadding(out int paddingFrames);

        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig] int GetMixFormat(out IntPtr format);

        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig] int Start();

        [PreserveSig] int Stop();

        [PreserveSig] int Reset();

        [PreserveSig] int SetEventHandle(IntPtr eventHandle);

        [PreserveSig] int GetService(ref Guid iid, out IntPtr service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);

        [PreserveSig] int ReleaseBuffer(int frames);

        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, out IntPtr activatedInterface);
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IDisposable
    {
        public ManualResetEventSlim Completed { get; } = new(false);

        public IActivateAudioInterfaceAsyncOperation? Operation { get; private set; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            Operation = activateOperation;
            Completed.Set();
            return 0;
        }

        public void Dispose() => Completed.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;

        public uint TargetProcessId;

        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort VariantType;

        public ushort Reserved1;

        public ushort Reserved2;

        public ushort Reserved3;

        public uint BlobSize;

        public IntPtr BlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;

        public ushort Channels;

        public uint SamplesPerSecond;

        public uint AverageBytesPerSecond;

        public ushort BlockAlign;

        public ushort BitsPerSample;

        public ushort ExtraSize;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid iid,
        IntPtr activationParams,
        [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
