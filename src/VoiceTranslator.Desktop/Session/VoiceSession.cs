using System.Diagnostics;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;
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
    /// <summary>会话标识（session-时间戳-进程号）：日志、JSONL 与记录文件名同源（FR-702）。</summary>
    public string SessionId { get; init; } = string.Empty;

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

    /// <summary>停止时 VAD 仍开口的那一段的语音时长（收尾前测得）；没有开口段为 0（Q-14）。</summary>
    public TimeSpan StopOpenSegment { get; init; }

    /// <summary>停止时开口段是否被补成了段（短于最短有效时长会丢弃，Q-14）。</summary>
    public bool StopOpenSegmentFlushed { get; init; }

    /// <summary>提前送翻：已送翻的单元数（本地 VAD 切段路径下为 0）。</summary>
    public long CommitUnits { get; init; }

    /// <summary>提前送翻：因 10s 音频上限或停止而强制终结的次数。</summary>
    public long CommitForcedTruncations { get; init; }

    /// <summary>提前送翻：强制截断/停止尾段按句拆分后额外产出的单元数（即额外翻译调用数）。</summary>
    public long CommitSplitUnits { get; init; }

    /// <summary>提前送翻：送帧队列积压丢弃的 20ms 帧数（D-02：不追补）。</summary>
    public long CommitDroppedFrames { get; init; }

    /// <summary>提前送翻：已开启的识别任务数（10s 截断会重开任务，连接复用）。</summary>
    public long CommitSessions { get; init; }

    /// <summary>提前送翻：finish-task 等待服务端终结超时的次数（超时即不产出尾段，避免半截字幕）。</summary>
    public long CommitFinishTimeouts { get; init; }

    /// <summary>提前送翻：识别链路失败原因；正常为 null。</summary>
    public string? CommitFailure { get; init; }

    /// <summary>停止宽限上限（Q-14：约 1.5s 有界宽限）。</summary>
    public TimeSpan StopGrace { get; init; }

    /// <summary>本次停止实际等待的宽限时长（没有待完成段时为 0）。</summary>
    public TimeSpan StopGraceElapsed { get; init; }

    /// <summary>因会话停止而没跑完的段数（通道内 + 管线在飞 + 播放队列，Q-14 取证口径）。</summary>
    public int StoppedDrops { get; init; }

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
/// - **停止**（FR-501，按 Q-14 修订）：先停采集与分发并且不再产生新段，把环形缓冲剩余帧喂完、
///   把 VAD 开口段 Flush 成段、把通道里已切出的段照常提交，再给 <see cref="StopGraceDuration"/>（1.5s）
///   有界宽限等它们跑完；宽限期到（或没有待完成段）后取消在飞请求、释放播放与采集设备、清空播放队列，
///   并释放供应商客户端连接。开口段时长、宽限用时与因停止丢掉的段数都写进会话快照，界面可见。
///
/// 供应商客户端由调用方按配置创建并**交给本类托管生命周期**（合成客户端池大小即
/// `providers.tts.concurrency`，见 docs/翻译流水线设计.md §2.2）。ITranslator 无连接需要释放。
/// </summary>
internal sealed class VoiceSession : IAsyncDisposable
{
    /// <summary>
    /// 停止宽限上限（Q-14 方案 b）：停止时先把 VAD 开口段 Flush 成段，再最多等这么久让已切出与在飞的段跑完，
    /// 超时后仍按 FR-501 立即释放设备与连接。取值同时计入会话快照，界面据此告诉用户等在哪里。
    /// </summary>
    public static TimeSpan StopGraceDuration { get; } = TimeSpan.FromSeconds(1.5);

    private readonly AppConfiguration _configuration;
    private readonly ISpeechRecognizer _recognizer;
    private readonly ITranslator _translator;
    private readonly IReadOnlyList<ISpeechSynthesizer> _synthesizers;
    private readonly Language _language;
    private readonly Stopwatch _clock = new();
    private readonly AutoResetEvent _segmentReady = new(false);
    private readonly string _sessionId = $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}";

    private ISpeechCapture? _capture;
    private Task? _deviceWatchTask;
    private SessionLogObserver? _logObserver;
    private int _captureRecoveries;
    private string? _captureRecoveryHint;
    private volatile bool _captureRestartRequested;
    private string? _lastDefaultRenderDeviceId;
    private DateTimeOffset _lastDeviceWatchErrorAt = DateTimeOffset.MinValue;
    private OriginalAudioDucker? _ducker;
    private CaptureSegmentFeed? _feed;
    private WasapiPcmPlayer? _player;
    private PlaybackQueue? _queue;
    private SegmentScheduler? _scheduler;
    private EarlyCommitCoordinator? _commit;
    private PlaybackPump? _pump;
    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _intake;
    private Thread? _captureThread;
    private Thread? _dispatchThread;
    private Task? _pumpTask;
    private Exception? _failure;
    private bool _running;
    private bool _started;
    private bool _providersDisposed;
    private long _submitted;
    private long _unsubmittedDropped;
    private long _utteranceSequence;
    private TimeSpan _stopOpenSegment;
    private bool _stopOpenSegmentFlushed;
    private TimeSpan _stopGraceElapsed;

    /// <param name="configuration">已校验的配置快照；`audio.*` 与 `providers.tts.concurrency` 由调用方保证一致。</param>
    /// <param name="recognizer">识别客户端，会话停止时释放。</param>
    /// <param name="translator">翻译客户端（无连接释放）。</param>
    /// <param name="synthesizers">合成客户端池，池大小即合成并发上限（D-16）。</param>
    /// <param name="language">源语言，默认英文（英→中；2026-12-18 修订 D-04 的默认方向，界面可改）。</param>
    public VoiceSession(
        AppConfiguration configuration,
        ISpeechRecognizer recognizer,
        ITranslator translator,
        IReadOnlyList<ISpeechSynthesizer> synthesizers,
        Language language = Language.En)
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

        RuntimeLog.Info(
            LogArea.Startup,
            $"[{_sessionId}] 会话开始：源语言={(_language == Language.En ? "en（英→中）" : "zh（中→英）")}；"
            + $"音源={audio.Input.Source}；采集缓冲 {audio.Capture.BufferSeconds}s；"
            + $"VAD 门限 {audio.Vad.SpeechThresholdDbfs}dBFS、断句 {audio.Vad.EndSilenceMs}ms、首段 {audio.Vad.FirstSegmentEndSilenceMs}ms、"
            + $"最长 {audio.Vad.MaxSegmentMs}ms、最短 {audio.Vad.MinSpeechMs}ms、预卷 {audio.Vad.PreRollMs}ms、"
            + $"静音门限 {audio.Vad.SilenceGateDbfs}dBFS/{audio.Vad.SilenceGateHoldMs}ms；"
            + $"播报={audio.Output.Speak}，音量={audio.Output.Volume}，静音={audio.Output.Mute}，"
            + $"原声处理={audio.Output.Ducking}，声道偏置={audio.Output.ChannelBias}；"
            + $"回声抑制={audio.Echo.Enabled}；合成客户端 {_synthesizers.Count} 个；"
            + $"待播上限 {audio.Output.BacklogMaxAudioMs}ms/{audio.Output.BacklogMaxSegments} 段。");

        ISpeechCapture? capture = null;
        try
        {
            // 指定应用音源：目标进程只需解析一次，采集与「原声处理」的作用对象都用它。
            (int ProcessId, string Name)? appTarget = source == AudioInputSource.Application
                ? ProcessLoopbackCapture.ResolveTarget(audio.Input.App)
                : null;

            capture = CreateCapture(audio, appTarget);
            _capture = capture;

            // 输出设备目前只支持系统默认设备（audio.output.device 的显式选择尚未实现，见音频链路 §8）。
            var player = new WasapiPcmPlayer(
                null,
                audio.Output.Volume,
                audio.Output.Mute,
                ChannelBiasRules.Parse(audio.Output.ChannelBias));
            _player = player;

            // Q-06：播报时压低/静音原声。作用对象按音源决定（2026-12-18 修订：不再动输出端点，
            // 否则会把本应用译文一起静音，且对指定应用音源完全无效）。
            var duckTarget = AudioOutputConfiguration.ResolveDuckTarget(
                audio.Input.Source,
                audio.Output.Speak,
                audio.Output.Ducking);
            if (duckTarget != AudioDuckTarget.None)
            {
                _ducker = new OriginalAudioDucker(
                    audio.Output.Ducking,
                    duckTarget,
                    appTarget?.ProcessId,
                    appTarget?.Name);
            }

            // 回声抑制只在「采集音频里可能含本应用播报」时启用；指定应用音源是进程环回，
            // 采不到本应用输出，启用只会把与译文同时被采到的真实原声误判为回声（P-03）。
            var echoSuppressor = audio.Echo.CreateEchoSuppressor(audio.Input.Source);

            var queue = audio.Output.CreatePlaybackQueue();
            _queue = queue;
            var scheduler = new SegmentScheduler(
                _recognizer,
                _translator,
                _synthesizers,
                queue,
                timeouts: null,
                clock: () => _clock.Elapsed,
                echoSuppressor: echoSuppressor,
                speakTranslation: audio.Output.Speak);
            _scheduler = scheduler;

            RuntimeLog.Info(
                LogArea.Playback,
                $"[{_sessionId}] 原声处理：{audio.Output.Ducking}，作用对象="
                + (_ducker is null ? "不处理" : _ducker.ScopeDescription)
                + $"；回声抑制={(echoSuppressor is null
                    ? (audio.Echo.Enabled
                        ? "停用（指定应用音源为进程环回，采不到本应用输出，FR-107 不适用）"
                        : "停用（audio.echo.enabled=false）")
                    : "启用")}。");

            _stop = new CancellationTokenSource();
            _intake = new CancellationTokenSource();

            // 停止时先停采集/分发（_intake），播放泵（_stop）要活到宽限期结束，让在飞段还能出声并进入 Completed。
            var token = _stop.Token;
            var intakeToken = _intake.Token;

            capture.Start();

            // 设备热插拔/默认设备切换：监视默认输出设备，变化后重置播放设备并重建采集（R-04）。
            _deviceWatchTask = Task.Run(() => WatchDefaultDevice(intakeToken), intakeToken);

            // 采集启动后再建切句装配：段的时间原点与会话时钟、采集流起点对齐。
            // 提前送翻（识别器实现 IStreamingSpeechRecognizer 时）：本地 VAD 不再切段，整帧直接交给识别协调器，
            // 断句口径统一到服务端的 max_sentence_silence（docs/翻译流水线设计.md「提前送翻」）。
            var commit = CreateEarlyCommit();
            _commit = commit;
            var feed = new CaptureSegmentFeed(
                capture.Buffer,
                audio.Vad.ToVadOptions(),
                () => _clock.Elapsed,
                _language,
                frameSink: commit is null ? null : frame => commit.Accept(frame));
            _feed = feed;

            var pump = new PlaybackPump(
                queue,
                player,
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
            _pump = pump;
            _pumpTask = pump.RunAsync(token);

            _captureThread = new Thread(() => CaptureLoop(feed, capture, intakeToken))
            {
                IsBackground = true,
                Name = "vt-capture-vad",
            };
            _captureThread.Start();

            if (_commit is null)
            {
                _dispatchThread = new Thread(() => DispatchLoop(_feed, intakeToken))
                {
                    IsBackground = true,
                    Name = "vt-segment-dispatch",
                };
                _dispatchThread.Start();
            }
            else
            {
                // 送翻单元由协调器直接回调提交，不再需要段通道分发线程。
                _ = _commit.RunAsync(intakeToken);
            }

            _logObserver = new SessionLogObserver(
                _sessionId,
                scheduler,
                queue,
                feed,
                () => _capture,
                () => _player,
                () => Volatile.Read(ref _captureRecoveries),
                () => pump.FramesWritten,
                () => _clock.Elapsed);
            _logObserver.Start();

            _running = true;
            _started = true;

            RuntimeLog.Info(
                LogArea.Capture,
                $"[{_sessionId}] 会话已启动：采集设备 {capture.DeviceName}；"
                + $"输出设备 {player.DeviceName}（{player.MixFormat.SampleRate}Hz/{player.MixFormat.Channels}ch/"
                + $"{player.MixFormat.BitsPerSample}bit）；采集线程 vt-capture-vad、分发线程 vt-segment-dispatch、播放泵已运行。");
        }
        catch (Exception ex)
        {
            RuntimeLog.Error(LogArea.Startup, $"[{_sessionId}] 会话启动失败，正在回滚设备与线程。", ex);
            _stop?.Cancel();
            _intake?.Cancel();
            _pumpTask?.Wait(TimeSpan.FromSeconds(2));
            _stop?.Dispose();
            _stop = null;
            _intake?.Dispose();
            _intake = null;
            _ducker?.Dispose();
            _ducker = null;
            _player?.Dispose();
            _player = null;
            capture?.Dispose();
            _capture = null;
            _scheduler = null;
            _commit = null;
            _queue = null;
            _pump = null;
            _pumpTask = null;
            _feed = null;
            _logObserver?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _logObserver = null;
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
        RuntimeLog.Info(LogArea.Shutdown, $"[{_sessionId}] 会话停止开始：先停采集与分发，再给 {StopGraceDuration.TotalSeconds:F1}s 有界宽限收尾。");

        // 第一步：只停采集与分发，不再产生新帧、新段；播放泵与管线先留着，让宽限期内的段还能跑完。
        _intake!.Cancel();
        _segmentReady.Set();

        // 采集/分发线程在本线程内退出：先 stop 采集，再等待，避免 join 期间还在写通道。
        _captureThread?.Join(TimeSpan.FromSeconds(2));
        _dispatchThread?.Join(TimeSpan.FromSeconds(2));
        _capture?.Stop();

        var feed = _feed;
        if (feed is not null)
        {
            // Q-14 方案 b：先把环形缓冲里剩下的整帧喂完，再收尾成段，
            // 然后让已切出（或已终结）的段照常提交——「说完最后一句立刻点停止」不再必然丢句。
            feed.Pump();

            if (_commit is not null)
            {
                // 提前送翻：尾段由服务端终结文本决定（finish-task 取回），不是本地 VAD 的静音判定。
                await _commit.StopAsync().ConfigureAwait(false);

                RuntimeLog.Info(
                    LogArea.Shutdown,
                    $"[{_sessionId}] 停止收尾（提前送翻）：尾段由服务端终结文本决定，"
                    + $"送翻单元 {_commit.Units} 个，累计提交 {Interlocked.Read(ref _submitted)} 段。");
            }
            else
            {
                var flush = feed.Flush();
                _stopOpenSegment = flush.OpenSegment;
                _stopOpenSegmentFlushed = flush.EmittedSegments > 0;
                SubmitRemainingSegments(feed);

                RuntimeLog.Info(
                    LogArea.Shutdown,
                    $"[{_sessionId}] 停止收尾：VAD 开口段 {flush.OpenSegment.TotalSeconds:F2}s"
                    + $"（{(flush.EmittedSegments > 0 ? $"已补成 {flush.EmittedSegments} 段" : "未达到成段时长")}），"
                    + $"通道残留 {feed.ChannelPending} 段，累计提交 {Interlocked.Read(ref _submitted)} 段。");
            }
        }

        // 有界宽限：最多 StopGraceDuration，等已切出与在飞的段到达终态；超时后按 FR-501 强制收尾。
        var scheduler = _scheduler;
        if (scheduler is not null && _failure is null && scheduler.PendingCount > 0)
        {
            var graceStarted = _clock.Elapsed;
            var pendingAtGrace = scheduler.PendingCount;
            using var grace = new CancellationTokenSource(StopGraceDuration);
            try
            {
                await scheduler.WaitForIdleAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 宽限期到：剩余段由下面的 DisposeAsync 以 SessionStopped 收尾（FR-501）。
            }

            _stopGraceElapsed = _clock.Elapsed - graceStarted;
            RuntimeLog.Info(
                LogArea.Shutdown,
                $"[{_sessionId}] 停止宽限：等待 {pendingAtGrace} 段结束，用时 {_stopGraceElapsed.TotalSeconds:F2}s / 上限 {StopGraceDuration.TotalSeconds:F1}s；"
                + $"仍未结束 {scheduler.PendingCount} 段（超时将按会话停止丢弃）。");
        }

        // 第二步：取消在飞请求与播放泵，释放设备与连接。
        _stop!.Cancel();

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

        // 调度器停完后补齐最后一批段的终态行（停止期间被丢弃的段在这里落日志），再释放观测器。
        if (_logObserver is not null)
        {
            await _logObserver.DisposeAsync().ConfigureAwait(false);
            _logObserver = null;
        }

        if (_commit is not null)
        {
            await _commit.DisposeAsync().ConfigureAwait(false);
        }

        _clock.Stop();

        _ducker?.Dispose();
        _ducker = null;
        _player?.Dispose();
        var snapshot = BuildSnapshot(feed, _player?.IsReleased ?? false);

        _capture?.Dispose();
        await DisposeProvidersAsync().ConfigureAwait(false);

        LogFinalSummary(snapshot);

        // 释放大块缓冲与设备引用：环形缓冲（默认 30s ≈ 960KB）、段通道与播放队列随会话结束回收。
        FinalSnapshot = snapshot;
        _feed = null;
        _capture = null;
        _player = null;
        _queue = null;
        _scheduler = null;
        _commit = null;
        _pump = null;
        _stop.Dispose();
        _stop = null;
        _intake?.Dispose();
        _intake = null;
    }

    /// <summary>停止后的一次性汇总：用户反馈问题时只用这一段也能看出会话规模、丢弃与失败。</summary>
    private void LogFinalSummary(VoiceSessionSnapshot snapshot)
    {
        var level = snapshot.Failure is null ? LogLevel.Info : LogLevel.Error;
        RuntimeLog.Write(
            level,
            LogArea.Shutdown,
            $"[{_sessionId}] 会话结束：时长 {snapshot.Elapsed.TotalSeconds:F1}s；音源 {snapshot.InputSource}；"
            + $"采集设备 {snapshot.CaptureDevice}；输出设备 {snapshot.OutputDevice}；"
            + $"采集回调 {snapshot.CaptureCallbacks}，设备字节 {snapshot.CaptureDeviceBytes}，环形缓冲丢弃 {snapshot.CaptureDroppedBytes} 字节，"
            + $"连续静音 {snapshot.SilentFor.TotalSeconds:F1}s，设备重建 {snapshot.CaptureRecoveries} 次；"
            + $"切句帧 {snapshot.FramesPumped}，切出 {snapshot.SegmentsIngested} 段，通道挤出 {snapshot.ChannelEvicted}，残留 {snapshot.ChannelPending}；"
            + $"提交 {snapshot.SubmittedSegments} 段，未提交丢弃 {snapshot.UnsubmittedDropped}，停止丢弃 {snapshot.StoppedDrops}；"
            + $"积压丢弃 {snapshot.BacklogDrops}，阶段暂停丢弃 {snapshot.StagePausedDrops}，熔断 {snapshot.CircuitBreakerTrips} 次，"
            + $"回声过滤 {snapshot.EchoSuppressedCount}；"
            + $"停止收尾：开口段 {snapshot.StopOpenSegment.TotalSeconds:F2}s（{(snapshot.StopOpenSegmentFlushed ? "已补段" : "未成段")}），"
            + $"宽限 {snapshot.StopGraceElapsed.TotalSeconds:F2}s；"
            + $"播放写入 {snapshot.FramesWritten} 帧，欠载 {snapshot.Underruns} 次，输出设备已释放={snapshot.OutputReleased}，"
            + $"播放设备重建 {snapshot.PlayerReopenCount} 次；供应商客户端已释放。",
            snapshot.Failure);

        foreach (var pause in snapshot.Pauses)
        {
            RuntimeLog.Warn(LogArea.Shutdown, $"[{_sessionId}] 停止时阶段仍在暂停：{pause.Stage}（剩余 {pause.Remaining.TotalMilliseconds:F0}ms）。");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>
    /// 停止时把段通道里已切出的段交给调度器（Q-14）：不再像旧口径那样直接丢弃，
    /// 交给宽限期跑完；调度器已停止（异常路径）时仍按未提交丢弃计数。
    /// </summary>
    private void SubmitRemainingSegments(CaptureSegmentFeed feed)
    {
        while (feed.TryTake(out var segment, out var pcm))
        {
            if (segment is null || Segment.IsTerminal(segment.State))
            {
                continue;
            }

            try
            {
                _scheduler!.Submit(segment, pcm);
                Interlocked.Increment(ref _submitted);
                RuntimeLog.Debug(
                    LogArea.Shutdown,
                    $"[{_sessionId}] 停止时补交段 {segment.Id}：Pcm {segment.PcmStart.TotalSeconds:F2}～{segment.PcmEnd.TotalSeconds:F2}s。");
            }
            catch (InvalidOperationException)
            {
                segment.Drop(
                    SegmentDropReason.SessionStopped,
                    _clock.Elapsed,
                    "会话停止：调度器已结束，该段未提交管线（FR-501）。");
                Interlocked.Increment(ref _unsubmittedDropped);
            }
        }
    }

    /// <summary>
    /// 提前送翻协调器：识别器支持流式会话时创建，本地 VAD 随之退化为「不切段」。
    /// 断句阈值与 10s 音频上限来自 <c>providers.asr.maxSentenceSilence</c> / <c>providers.asr.maxUtteranceSeconds</c>。
    /// </summary>
    private EarlyCommitCoordinator? CreateEarlyCommit()
    {
        if (_recognizer is not IStreamingSpeechRecognizer streaming)
        {
            return null;
        }

        var asr = _configuration.Providers.Asr;
        var options = new EarlyCommitOptions
        {
            MaxSentenceSilenceMs = asr.MaxSentenceSilence,
            MaxUtterance = TimeSpan.FromSeconds(asr.MaxUtteranceSeconds),
            StopGrace = StopGraceDuration,
        };

        return new EarlyCommitCoordinator(streaming, options, SubmitUtterance, () => _clock.Elapsed);
    }

    /// <summary>把送翻单元提交给管线：段由单元产出，音频区间与送翻信号时刻都来自协调器。</summary>
    private void SubmitUtterance(RecognizedUtterance utterance)
    {
        var segment = new Segment(
            $"u-{Interlocked.Increment(ref _utteranceSequence):D6}",
            _language,
            utterance.PcmStart,
            utterance.PcmEnd,
            utterance.TriggeredAt,
            utterance.Forced,
            utterance.AudioOrigin);

        try
        {
            _scheduler!.SubmitRecognized(segment, utterance.Text);
            Interlocked.Increment(ref _submitted);
        }
        catch (InvalidOperationException)
        {
            segment.Drop(
                SegmentDropReason.SessionStopped,
                _clock.Elapsed,
                "会话停止：调度器已结束，该送翻单元未提交管线（FR-501）。");
            Interlocked.Increment(ref _unsubmittedDropped);
        }
    }

    /// <summary>指定应用音源（FR-106）：按 audio.input.app 解析目标进程，打开进程树环回。</summary>
    private static ProcessLoopbackCapture CreateApplicationCapture(
        AudioConfiguration audio,
        (int ProcessId, string Name)? target)
    {
        var (processId, name) = target ?? ProcessLoopbackCapture.ResolveTarget(audio.Input.App);
        return new ProcessLoopbackCapture(processId, name, TimeSpan.FromSeconds(audio.Capture.BufferSeconds));
    }

    /// <summary>
    /// 按当前配置创建采集源：启动与设备失效后的自动重建共用（R-04）。
    /// <paramref name="target"/> 是启动阶段已解析的指定应用目标；重建时不传，按配置重新解析。
    /// </summary>
    private static ISpeechCapture CreateCapture(
        AudioConfiguration audio,
        (int ProcessId, string Name)? target = null)
    {
        var device = string.IsNullOrWhiteSpace(audio.Input.Device) ? null : audio.Input.Device;
        var duration = TimeSpan.FromSeconds(audio.Capture.BufferSeconds);

        return audio.Input.Source.ToLowerInvariant() switch
        {
            "app" => CreateApplicationCapture(audio, target),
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
            RuntimeLog.Warn(
                LogArea.Device,
                $"[{_sessionId}] 采集设备异常（{reason}）：{delays[attempt].TotalSeconds:F0}s 后第 {attempt + 1}/{delays.Length} 次重建。");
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
                var recoveries = Interlocked.Increment(ref _captureRecoveries);
                _captureRecoveryHint = null;
                RuntimeLog.Info(
                    LogArea.Device,
                    $"[{_sessionId}] 采集设备重建成功（第 {attempt + 1} 次，累计 {recoveries} 次）：{replacement.DeviceName}。");
                return true;
            }
            catch (Exception ex)
            {
                reason = $"采集设备重建失败（{ex.Message}）";
                RuntimeLog.Warn(LogArea.Device, $"[{_sessionId}] 采集设备重建失败（第 {attempt + 1}/{delays.Length} 次）。", ex);
            }
        }

        _captureRecoveryHint = $"{reason}：已放弃自动重建，请检查设备后重新开始会话。";
        RuntimeLog.Error(LogArea.Device, $"[{_sessionId}] 采集设备 {delays.Length} 次重建均失败，会话将结束：{reason}。");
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
                        RuntimeLog.Info(
                            LogArea.Device,
                            $"[{_sessionId}] 默认输出设备已切换：{previous} → {identity}；重置播放设备并请求重建采集（R-04）。");
                        _player?.ResetDevice();
                        _captureRestartRequested = true;
                    }
                }
                catch (Exception ex)
                {
                    // 设备切换过程中枚举可能短暂失败，下一轮再试；每分钟最多记一条，避免刷屏。
                    var now = DateTimeOffset.Now;
                    if (now - _lastDeviceWatchErrorAt > TimeSpan.FromMinutes(1))
                    {
                        _lastDeviceWatchErrorAt = now;
                        RuntimeLog.Debug(LogArea.Device, $"[{_sessionId}] 枚举默认输出设备失败（下一轮重试）：{ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // 监视线程不能影响会话。
            RuntimeLog.Error(LogArea.Device, $"[{_sessionId}] 默认设备监视线程退出（会话继续，但不再自动跟随设备切换）。", ex);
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
                RuntimeLog.Error(
                    LogArea.Capture,
                    $"[{_sessionId}] 采集设备报告错误（设备 {capture.DeviceName}）：{error.GetType().Name}: {error.Message}",
                    error);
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
                var submitted = Interlocked.Increment(ref _submitted);

                // 每段一行：切句产出与提交时刻（分发线程，低频，不在音频回调热路径上）。
                RuntimeLog.Info(
                    LogArea.Segmentation,
                    $"[{_sessionId}] 段 {segment.Id} 提交管线：Pcm {segment.PcmStart.TotalSeconds:F2}～{segment.PcmEnd.TotalSeconds:F2}s"
                    + $"（{(segment.PcmEnd - segment.PcmStart).TotalSeconds:F2}s）；通道残留 {feed.ChannelPending}；累计提交 {submitted}。");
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
            SessionId = _sessionId,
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
            StopOpenSegment = _stopOpenSegment,
            StopOpenSegmentFlushed = _stopOpenSegmentFlushed,
            CommitUnits = _commit?.Units ?? 0,
            CommitForcedTruncations = _commit?.ForcedTruncations ?? 0,
            CommitSplitUnits = _commit?.SplitUnits ?? 0,
            CommitDroppedFrames = _commit?.DroppedFrames ?? 0,
            CommitSessions = _commit?.Sessions ?? 0,
            CommitFinishTimeouts = _commit?.FinishTimeouts ?? 0,
            CommitFailure = _commit?.Failure?.Message,
            StopGrace = StopGraceDuration,
            StopGraceElapsed = _stopGraceElapsed,
            StoppedDrops = segments.Count(segment => segment.DropReason == SegmentDropReason.SessionStopped),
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
                    segment.PcmEnd,
                    segment.TranslationCompletedAt is { } translatedAt ? translatedAt - segment.PcmEnd : null))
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
        RuntimeLog.Error(
            LogArea.Pipeline,
            $"[{_sessionId}] 会话失败，已取消采集与播放（界面会显示异常状态）：{error.GetType().Name}: {error.Message}",
            error);
        Interlocked.CompareExchange(ref _failure, error, null);
        _intake?.Cancel();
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
