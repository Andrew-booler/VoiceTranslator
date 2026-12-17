using System.Diagnostics;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Session;

/// <summary>
/// 会话停止后落定的统计快照（诊断、日志与会话记录取用；NFR-11）。
/// 采集侧、切句/通道、管线与播放四段的计数都在这里汇总，避免诊断入口直接摸内部对象。
/// </summary>
internal sealed record VoiceSessionSnapshot
{
    public string InputSource { get; init; } = string.Empty;

    public string CaptureDevice { get; init; } = string.Empty;

    /// <summary>距最近一次检测到有效信号的时长（FR-105）：有回调但长期为静音时用于告警。</summary>
    public TimeSpan SilentFor { get; init; }

    /// <summary>采集设备失效后自动重建成功的次数（拔耳机/切蓝牙后的自愈能力）。</summary>
    public int CaptureRecoveries { get; init; }

    /// <summary>正在重建采集设备时的可读提示；无需提示为 null。</summary>
    public string? CaptureRecoveryHint { get; init; }

    public string OutputDevice { get; init; } = string.Empty;

    /// <summary>系统混音音源时输出端点是否静音；麦克风或读取失败为 null（FR-105）。</summary>
    public bool? SystemMuted { get; init; }

    public TimeSpan Elapsed { get; init; }

    public long CaptureCallbacks { get; init; }

    public long CaptureDeviceBytes { get; init; }

    public long CaptureDroppedBytes { get; init; }

    public long FramesPumped { get; init; }

    public VoiceActivityStats? Vad { get; init; }

    public long SegmentsIngested { get; init; }

    public int ChannelPending { get; init; }

    public long ChannelEvicted { get; init; }

    public IReadOnlyList<Segment> RecentEvicted { get; init; } = Array.Empty<Segment>();

    public long SubmittedSegments { get; init; }

    /// <summary>尚未到终态的段数（运行中可读）。</summary>
    public int PendingSegments { get; init; }

    public long UnsubmittedDropped { get; init; }

    public IReadOnlyList<Segment> Segments { get; init; } = Array.Empty<Segment>();

    /// <summary>段的只读投影，界面轮询字幕与状态取用（避免直接读可变对象）。</summary>
    public IReadOnlyList<SegmentSummary> SegmentSummaries { get; init; } = Array.Empty<SegmentSummary>();

    /// <summary>当前处于熔断暂停期的阶段（FR-507）；无暂停时为空。</summary>
    public IReadOnlyList<StagePause> Pauses { get; init; } = Array.Empty<StagePause>();

    public int EchoSuppressedCount { get; init; }

    public IReadOnlyDictionary<EchoSuppressionStrategy, int> EchoSuppressedByStrategy { get; init; }
        = new Dictionary<EchoSuppressionStrategy, int>();

    public long BacklogDrops { get; init; }

    public long StagePausedDrops { get; init; }

    public int CircuitBreakerTrips { get; init; }

    public long FramesWritten { get; init; }

    public long Underruns { get; init; }

    public bool OutputReleased { get; init; }

    public int PlayerReopenCount { get; init; }

    public Exception? Failure { get; init; }
}

/// <summary>
/// 真实会话装配（docs/音频链路设计.md §1～§7、docs/翻译流水线设计.md §4.1）：
/// WASAPI 采集（系统混音 / 麦克风）→ 环形缓冲 → 20ms 定长帧 → VAD 切句 → 有界段通道 → 三段管线
/// （ASR → 翻译 → 合成）→ 播放队列 → 播放泵 → 输出设备，串成连续会话。
///
/// - **流式**：采集线程每次只从环形缓冲取 640 字节（20ms）送入 VAD，不整段加载音频；
///   合成侧边产出边入播放队列，播放泵按帧写设备。
/// - **背压**：通道容量 4 段，满时由 <see cref="CaptureSegmentFeed"/> 挤掉最旧段并标
///   <see cref="SegmentDropReason.ChannelBacklog"/>，采集不阻塞。
/// - **配置**：`audio.input.*` / `audio.capture.*` / `audio.vad.*` / `audio.output.*` / `audio.echo.*`
///   全部从这里进入生产路径；`audio.output.volume` / `mute` 仍可运行期修改（FR-403）。
/// - **停止**（FR-501）：取消在飞请求、不等待优雅收尾；释放播放设备与采集设备、清空播放队列与段通道，
///   并释放供应商客户端连接。一个实例只能启动一次，重新开始请新建会话。
///
/// 供应商客户端由调用方按配置创建并**交给本类托管生命周期**（合成客户端池大小即
/// `providers.tts.concurrency`，见 docs/翻译流水线设计.md §2.2）。ITranslator 无连接需要释放。
/// </summary>
internal sealed class VoiceSession : IAsyncDisposable
{
    private readonly AppConfiguration _configuration;
    private readonly ISpeechRecognizer _recognizer;
    private readonly ITranslator _translator;
    private readonly IReadOnlyList<ISpeechSynthesizer> _synthesizers;
    private readonly Language _language;
    private readonly Stopwatch _clock = new();
    private readonly AutoResetEvent _segmentReady = new(false);

    private ISpeechCapture? _capture;
    private Task? _deviceWatchTask;
    private int _captureRecoveries;
    private string? _captureRecoveryHint;
    private volatile bool _captureRestartRequested;
    private string? _lastDefaultRenderDeviceId;
    private SystemAudioDucker? _ducker;    private CaptureSegmentFeed? _feed;
    private WasapiPcmPlayer? _player;
    private PlaybackQueue? _queue;
    private SegmentScheduler? _scheduler;
    private PlaybackPump? _pump;
    private CancellationTokenSource? _stop;
    private Thread? _captureThread;
    private Thread? _dispatchThread;
    private Task? _pumpTask;
    private Exception? _failure;
    private bool _running;
    private bool _started;
    private bool _providersDisposed;
    private long _submitted;
    private long _unsubmittedDropped;

    /// <param name="configuration">已校验的配置快照；`audio.*` 与 `providers.tts.concurrency` 由调用方保证一致。</param>
    /// <param name="recognizer">识别客户端，会话停止时释放。</param>
    /// <param name="translator">翻译客户端（无连接释放）。</param>
    /// <param name="synthesizers">合成客户端池，池大小即合成并发上限（D-16）。</param>
    /// <param name="language">源语言，默认中文（D-04；M3 由界面选择）。</param>
    public VoiceSession(
        AppConfiguration configuration,
        ISpeechRecognizer recognizer,
        ITranslator translator,
        IReadOnlyList<ISpeechSynthesizer> synthesizers,
        Language language = Language.Zh)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(synthesizers);

        if (synthesizers.Count == 0 && configuration.Audio.Output.Speak)
        {
            throw new ArgumentException("播报模式至少需要一个合成客户端（D-16：同一客户端不允许并行合成）。", nameof(synthesizers));
        }

        _configuration = configuration;
        _recognizer = recognizer;
        _translator = translator;
        _synthesizers = synthesizers;
        _language = language;
    }

    /// <summary>会话是否在运行。</summary>
    public bool IsRunning => _running;

    /// <summary>实际采集设备（启动后可用；运行中跟随的是启动时解析到的设备）。</summary>
    public string CaptureDevice => _capture?.DeviceName ?? string.Empty;

    /// <summary>实际输出设备（启动后可用）。</summary>
    public string OutputDevice => _player?.DeviceName ?? string.Empty;

    /// <summary>输出设备的混音格式描述（启动后可用）。</summary>
    public string OutputFormat => _player is { } player
        ? $"{player.MixFormat.SampleRate}Hz/{player.MixFormat.Channels}ch/{player.MixFormat.BitsPerSample}bit"
        : string.Empty;

    /// <summary>已提交到管线的段数（运行中可读，用于进度打印）。</summary>
    public long SubmittedSegments => Interlocked.Read(ref _submitted);

    /// <summary>运行中改播放音量（FR-403）：0～1，立即生效；未启动或已停止时忽略。</summary>
    public void SetOutputVolume(double volume) => _player?.Volume = volume;

    /// <summary>运行中改静音（FR-403）：立即生效，仍照常消费播放队列；未启动或已停止时忽略。</summary>
    public void SetOutputMute(bool mute) => _player?.Mute = mute;

    /// <summary>尚未到终态的段数。</summary>
    public int PendingSegments => _scheduler?.PendingCount ?? 0;

    /// <summary>停止后的统计快照；运行中为 null。</summary>
    public VoiceSessionSnapshot? FinalSnapshot { get; private set; }

    /// <summary>
    /// 取当前快照（M3 界面轮询用）：运行中即时采样，停止后返回 <see cref="FinalSnapshot"/>。
    /// 快照中的段列表为不可变投影，可在采集/管线继续运行时安全读取。
    /// </summary>
    public VoiceSessionSnapshot? CaptureSnapshot()
        => _running ? BuildSnapshot(_feed, _player?.IsReleased ?? false) : FinalSnapshot;

    /// <summary>启动会话：打开设备、建立管线与播放线程，开始连续采集（重复调用无副作用）。</summary>
    public void Start()
    {
        if (_running)
        {
            return;
        }

        if (_started)
        {
            throw new InvalidOperationException("会话已停止，不能重新启动（FR-501）；请新建会话实例。");
        }

        var audio = _configuration.Audio;
        var source = audio.Input.Source.ToLowerInvariant() switch
        {
            "microphone" => AudioInputSource.Microphone,
            "app" => AudioInputSource.Application,
            _ => AudioInputSource.SystemMix,
        };

        _clock.Restart();

        ISpeechCapture? capture = null;
        try
        {
            capture = CreateCapture(audio);
            _capture = capture;

            // 输出设备目前只支持系统默认设备（audio.output.device 的显式选择尚未实现，见音频链路 §8）。
            _player = new WasapiPcmPlayer(
                null,
                audio.Output.Volume,
                audio.Output.Mute,
                ChannelBiasRules.Parse(audio.Output.ChannelBias));

            // Q-06：播报时压低/静音原声只对系统混音音源有意义；默认 off 不构造。
            if (source == AudioInputSource.SystemMix
                && audio.Output.Speak
                && !string.Equals(audio.Output.Ducking, "off", StringComparison.OrdinalIgnoreCase))
            {
                _ducker = new SystemAudioDucker(audio.Output.Ducking);
            }

            _queue = audio.Output.CreatePlaybackQueue();
            _scheduler = new SegmentScheduler(
                _recognizer,
                _translator,
                _synthesizers,
                _queue,
                timeouts: null,
                clock: () => _clock.Elapsed,
                echoSuppressor: audio.Echo.CreateEchoSuppressor(),
                speakTranslation: audio.Output.Speak);

            _stop = new CancellationTokenSource();
            var token = _stop.Token;

            capture.Start();

            // 设备热插拔/默认设备切换：监视默认输出设备，变化后重置播放设备并重建采集（R-04）。
            _deviceWatchTask = Task.Run(() => WatchDefaultDevice(token));

            // 采集启动后再建切句装配：段的时间原点与会话时钟、采集流起点对齐。
            _feed = new CaptureSegmentFeed(capture.Buffer, audio.Vad.ToVadOptions(), () => _clock.Elapsed, _language);

            _pump = new PlaybackPump(
                _queue,
                _player,
                (segmentId, audibleAt) =>
                {
                    _ducker?.Enter();
                    _scheduler.NotifySegmentPlaying(segmentId, audibleAt);
                },
                (segmentId, audibleEnd) =>
                {
                    _ducker?.Exit();
                    _scheduler.NotifySegmentPlayed(segmentId, audibleEnd);
                },
                clock: () => _clock.Elapsed);
            _pumpTask = _pump.RunAsync(token);

            _captureThread = new Thread(() => CaptureLoop(_feed, capture, token))
            {
                IsBackground = true,
                Name = "vt-capture-vad",
            };
            _dispatchThread = new Thread(() => DispatchLoop(_feed, token))
            {
                IsBackground = true,
                Name = "vt-segment-dispatch",
            };
            _captureThread.Start();
            _dispatchThread.Start();

            _running = true;
            _started = true;
        }
        catch
        {
            _stop?.Cancel();
            _pumpTask?.Wait(TimeSpan.FromSeconds(2));
            _stop?.Dispose();
            _stop = null;
            _ducker?.Dispose();
            _ducker = null;
            _player?.Dispose();
            _player = null;
            capture?.Dispose();
            _capture = null;
            _scheduler = null;
            _queue = null;
            _pump = null;
            _pumpTask = null;
            _feed = null;
            _clock.Stop();
            throw;
        }
    }

    /// <summary>停止会话并释放设备与连接（FR-501）：不等待优雅收尾，重复调用无副作用。</summary>
    public async Task StopAsync()
    {
        if (!_running)
        {
            // 启动阶段失败时设备已由 Start 的清理分支释放，但客户端连接仍由本类托管。
            await DisposeProvidersAsync().ConfigureAwait(false);
            return;
        }

        _running = false;
        _stop!.Cancel();
        _segmentReady.Set();

        // 采集/分发线程在本线程内退出：先 stop 采集，再等待，避免 join 期间还在写通道。
        _captureThread?.Join(TimeSpan.FromSeconds(2));
        _dispatchThread?.Join(TimeSpan.FromSeconds(2));
        _capture?.Stop();

        var feed = _feed;
        if (feed is not null)
        {
            // 通道中未提交的段随会话结束（FR-501）：不补处理、不产生阶段打点。
            while (feed.TryTake(out var pending, out _))
            {
                if (pending is null || Segment.IsTerminal(pending.State))
                {
                    continue;
                }

                pending.Drop(
                    SegmentDropReason.SessionStopped,
                    _clock.Elapsed,
                    "会话停止：该段尚在段通道中，未提交管线（FR-501）。");
                Interlocked.Increment(ref _unsubmittedDropped);
            }
        }

        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }

            _pumpTask = null;
        }

        if (_scheduler is not null)
        {
            try
            {
                await _scheduler.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }
        }

        _clock.Stop();

        _ducker?.Dispose();
        _ducker = null;
        _player?.Dispose();
        var snapshot = BuildSnapshot(feed, _player?.IsReleased ?? false);

        _capture?.Dispose();
        await DisposeProvidersAsync().ConfigureAwait(false);

        // 释放大块缓冲与设备引用：环形缓冲（默认 30s ≈ 960KB）、段通道与播放队列随会话结束回收。
        FinalSnapshot = snapshot;
        _feed = null;
        _capture = null;
        _player = null;
        _queue = null;
        _scheduler = null;
        _pump = null;
        _stop.Dispose();
        _stop = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>指定应用音源（FR-106）：按 audio.input.app 解析目标进程，打开进程树环回。</summary>
    private static ProcessLoopbackCapture CreateApplicationCapture(AudioConfiguration audio)
    {
        var (processId, name) = ProcessLoopbackCapture.ResolveTarget(audio.Input.App);
        return new ProcessLoopbackCapture(processId, name, TimeSpan.FromSeconds(audio.Capture.BufferSeconds));
    }

    /// <summary>按当前配置创建采集源：启动与设备失效后的自动重建共用（R-04）。</summary>
    private static ISpeechCapture CreateCapture(AudioConfiguration audio)
    {
        var device = string.IsNullOrWhiteSpace(audio.Input.Device) ? null : audio.Input.Device;
        var duration = TimeSpan.FromSeconds(audio.Capture.BufferSeconds);

        return audio.Input.Source.ToLowerInvariant() switch
        {
            "app" => CreateApplicationCapture(audio),
            "microphone" => new WasapiSpeechCapture(AudioInputSource.Microphone, device, duration),
            _ => new WasapiSpeechCapture(AudioInputSource.SystemMix, device, duration),
        };
    }

    /// <summary>
    /// 采集设备失效或默认设备切换后按 1s / 2s / 5s 退避重建采集；成功则替换并继续会话，
    /// 三次都失败才把错误交给会话层（R-04、FR-105 的提示由快照里的 recoveryHint 承担）。
    /// </summary>
    private bool TryReplaceCapture(ref ISpeechCapture capture, string reason, CancellationToken token)
    {
        var delays = new[]
        {
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
        };

        for (var attempt = 0; attempt < delays.Length; attempt++)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            _captureRecoveryHint = $"{reason}，{delays[attempt].TotalSeconds:F0}s 后第 {attempt + 1} 次重建采集…";
            if (token.WaitHandle.WaitOne(delays[attempt]))
            {
                return false;
            }

            try
            {
                var replacement = CreateCapture(_configuration.Audio);
                replacement.Start();
                var previous = capture;
                capture = replacement;
                _capture = replacement;
                previous.Dispose();
                Interlocked.Increment(ref _captureRecoveries);
                _captureRecoveryHint = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = $"采集设备重建失败（{ex.Message}）";
            }
        }

        _captureRecoveryHint = $"{reason}：已放弃自动重建，请检查设备后重新开始会话。";
        return false;
    }

    /// <summary>每 2 秒比较默认输出设备；变化后重置播放设备并请求重建采集（拔耳机/切蓝牙）。</summary>
    private void WatchDefaultDevice(CancellationToken token)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            while (!token.IsCancellationRequested)
            {
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
                {
                    return;
                }

                // 指定应用音源不跟随系统默认设备。
                if (string.Equals(_configuration.Audio.Input.Source, "app", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    var identity = device.ID;
                    var previous = _lastDefaultRenderDeviceId;
                    _lastDefaultRenderDeviceId = identity;
                    if (previous is not null && !string.Equals(previous, identity, StringComparison.Ordinal))
                    {
                        _player?.ResetDevice();
                        _captureRestartRequested = true;
                    }
                }
                catch (Exception)
                {
                    // 设备切换过程中枚举可能短暂失败，下一轮再试。
                }
            }
        }
        catch (Exception)
        {
            // 监视线程不能影响会话。
        }
    }

    /// <summary>采集线程：按 20ms 节拍从环形缓冲取定长帧喂 VAD，有新段才唤醒分发线程。</summary>
    private void CaptureLoop(CaptureSegmentFeed feed, ISpeechCapture capture, CancellationToken token)
    {
        var frameDuration = TimeSpan.FromMilliseconds(20);
        var nextTick = _clock.Elapsed;

        while (!token.IsCancellationRequested)
        {
            if (_captureRestartRequested)
            {
                _captureRestartRequested = false;
                if (TryReplaceCapture(ref capture, "默认输出设备已切换", token))
                {
                    nextTick = _clock.Elapsed;
                }

                continue;
            }

            if (capture.Error is { } error)
            {
                if (TryReplaceCapture(ref capture, $"采集设备失效（{error.Message}）", token))
                {
                    nextTick = _clock.Elapsed;
                    continue;
                }

                RecordFailure(error);
                return;
            }

            if (feed.Pump() > 0)
            {
                _segmentReady.Set();
            }

            nextTick += frameDuration;
            var wait = nextTick - _clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                token.WaitHandle.WaitOne(wait);
            }
            else if (wait < -frameDuration)
            {
                // 线程被挂起超过一帧：重新对齐节拍，不补跑历史帧（D-02：不追补）。
                nextTick = _clock.Elapsed;
            }
        }
    }

    /// <summary>分发线程：把段通道里的段按顺序提交给调度器，提交不等待任何阶段完成（NFR-07）。</summary>
    private void DispatchLoop(CaptureSegmentFeed feed, CancellationToken token)
    {
        var handles = new[] { _segmentReady, token.WaitHandle };

        while (!token.IsCancellationRequested)
        {
            while (!token.IsCancellationRequested && feed.TryTake(out var segment, out var pcm))
            {
                if (segment is null)
                {
                    continue;
                }

                _scheduler!.Submit(segment, pcm);
                Interlocked.Increment(ref _submitted);
            }

            WaitHandle.WaitAny(handles, 50);
        }
    }

    private VoiceSessionSnapshot BuildSnapshot(CaptureSegmentFeed? feed, bool outputReleased)
    {
        var scheduler = _scheduler;
        var queue = _queue;
        var segments = scheduler?.Segments ?? Array.Empty<Segment>();
        var pauses = new List<StagePause>();

        if (scheduler is not null)
        {
            foreach (var stage in new[] { PipelineStage.Recognition, PipelineStage.Translation, PipelineStage.Synthesis })
            {
                if (scheduler.TryGetStagePause(stage, out var remaining))
                {
                    pauses.Add(new StagePause(stage.ToDisplayName(), remaining));
                }
            }
        }

        return new VoiceSessionSnapshot
        {
            InputSource = _configuration.Audio.Input.Source.ToLowerInvariant() switch
            {
                "microphone" => "麦克风（WASAPI Capture）",
                "app" => $"指定应用（{_configuration.Audio.Input.App}，进程环回）",
                _ => "系统混音（WASAPI Loopback）",
            },
            CaptureDevice = _capture?.DeviceName ?? string.Empty,
            SystemMuted = _capture?.SystemMuted,
            OutputDevice = _player?.DeviceName ?? string.Empty,
            Elapsed = _clock.Elapsed,
            CaptureCallbacks = _capture?.CallbackCount ?? 0,
            SilentFor = _capture?.SilentFor ?? TimeSpan.Zero,
            CaptureRecoveries = Volatile.Read(ref _captureRecoveries),
            CaptureRecoveryHint = Volatile.Read(ref _captureRecoveryHint),
            CaptureDeviceBytes = _capture?.DeviceBytes ?? 0,
            CaptureDroppedBytes = _capture?.Buffer.DroppedBytes ?? 0,
            FramesPumped = feed?.FramesPumped ?? 0,
            Vad = feed?.VadStats,
            SegmentsIngested = feed?.SegmentsIngested ?? 0,
            ChannelPending = feed?.ChannelPending ?? 0,
            ChannelEvicted = feed?.EvictedSegments ?? 0,
            RecentEvicted = feed?.RecentEvicted ?? Array.Empty<Segment>(),
            SubmittedSegments = Interlocked.Read(ref _submitted),
            PendingSegments = scheduler?.PendingCount ?? 0,
            UnsubmittedDropped = Interlocked.Read(ref _unsubmittedDropped),
            Segments = segments,
            SegmentSummaries = segments
                .Select(segment => new SegmentSummary(
                    segment.Id,
                    segment.State,
                    segment.SourceText,
                    segment.TranslatedText,
                    segment.DropReason,
                    segment.DropDetail,
                    segment.Latency,
                    segment.PcmStart,
                    segment.PcmEnd))
                .ToArray(),
            Pauses = pauses,
            EchoSuppressedCount = scheduler?.EchoSuppressedCount ?? 0,
            EchoSuppressedByStrategy = scheduler?.EchoSuppressedByStrategy
                ?? new Dictionary<EchoSuppressionStrategy, int>(),
            BacklogDrops = scheduler?.BacklogDrops ?? 0,
            StagePausedDrops = scheduler?.StagePausedDrops ?? 0,
            CircuitBreakerTrips = scheduler?.CircuitBreakerTrips ?? 0,
            FramesWritten = _pump?.FramesWritten ?? 0,
            Underruns = queue?.Underruns ?? 0,
            OutputReleased = outputReleased,
            PlayerReopenCount = _player?.ReopenCount ?? 0,
            Failure = _failure,
        };
    }

    private void RecordFailure(Exception error)
    {
        Interlocked.CompareExchange(ref _failure, error, null);
        _stop?.Cancel();
    }

    private async ValueTask DisposeProvidersAsync()
    {
        if (_providersDisposed)
        {
            return;
        }

        _providersDisposed = true;
        await _recognizer.DisposeAsync().ConfigureAwait(false);
        foreach (var synthesizer in _synthesizers)
        {
            await synthesizer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
