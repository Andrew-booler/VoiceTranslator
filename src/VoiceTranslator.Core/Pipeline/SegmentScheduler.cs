using System.Collections.Concurrent;
using System.Diagnostics;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 三段并行调度（docs/翻译流水线设计.md §2）：段内串行、跨段并行，识别单路、翻译 2 路、合成按客户端池并发，
/// 各阶段在飞段数由信号量限制，不为并发牺牲段序——音频帧严格按提交顺序送入
/// <see cref="PlaybackQueue"/>，积压丢弃时取消该段未完成的合成（FR-404）。
///
/// 播放侧契约：按 20ms 帧调用 <see cref="PlaybackQueue.TryReadFrame"/>；
/// 取到某段第一个数据帧（<see cref="PlaybackFrame.IsSegmentFirst"/>）时调用 <see cref="NotifySegmentPlaying"/>，
/// 写完该段末帧（<see cref="PlaybackFrame.IsSegmentEnd"/>）后调用 <see cref="NotifySegmentPlayed"/>。
/// 两个通知分别对应 SL 终点（首帧送入输出设备）与段的 Completed（docs/音频链路设计.md §5），
/// 同时以**预计可听时刻**登记该段的播放区间，供回声抑制策略 ① 判定（docs/翻译流水线设计.md §1.5）：
/// 可听时刻 = 写入时刻 + 设备缓冲与输出延迟，播放侧由 <see cref="PlaybackPump"/> 换算后传入。
/// </summary>
public sealed class SegmentScheduler : IAsyncDisposable
{
    /// <summary>翻译并发上限（docs/翻译流水线设计.md §2.2）。</summary>
    public const int DefaultTranslationConcurrency = 2;

    private readonly RecognitionStage _recognition;
    private readonly TranslationStage _translation;
    private readonly SynthesisStage[] _synthesisStages;
    private readonly PlaybackQueue _playback;
    private readonly IEchoSuppressor? _echoSuppressor;
    private readonly StageCircuitBreaker _circuit;
    private readonly Func<TimeSpan> _clock;
    private readonly bool _speakTranslation;

    private readonly SemaphoreSlim _recognitionGate = new(1, 1);
    private readonly SemaphoreSlim _translationGate = new(DefaultTranslationConcurrency, DefaultTranslationConcurrency);
    private readonly SemaphoreSlim _synthesisGate;
    private readonly ConcurrentQueue<int> _freeSynthesizers = new();

    private readonly object _sync = new();
    private readonly LinkedList<Feed> _order = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly List<Segment> _segments = new();
    private readonly List<string> _backlogVictims = new();
    private readonly ConcurrentDictionary<EchoSuppressionStrategy, int> _echoCounts = new();
    private readonly CancellationTokenSource _shutdown = new();

    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _outstanding;
    private long _backlogDrops;
    private long _stagePausedDrops;
    private int _translationActive;
    private int _maxTranslationActive;
    private int _synthesisActive;
    private int _maxSynthesisActive;

    /// <param name="recognizer">识别客户端：同一时刻只跑一个任务（D-16），并发由调度器串行化。</param>
    /// <param name="translator">翻译客户端：并发上限见 <see cref="DefaultTranslationConcurrency"/>。</param>
    /// <param name="synthesizers">
    /// 合成客户端池：同一客户端实例不允许并行合成（D-16 单连接口径），因此池大小即合成并发上限。
    /// 池为 1 时合成串行，行为与 <see cref="SegmentPipeline"/> 一致。
    /// </param>
    /// <param name="playbackQueue">段级播放队列，由播放侧消费。</param>
    /// <param name="clock">会话单调时钟；默认从构造时开始计时（FR-702）。</param>
    /// <param name="echoSuppressor">
    /// 回声抑制策略（D-17）：在 <see cref="SegmentState.Recognized"/> 之后、投递翻译之前判定，
    /// 命中即以 <see cref="SegmentDropReason.EchoSuppressed"/> 丢弃该段。为 null 时不判定（不播报模式与取证入口）。
    /// </param>
    /// <param name="circuitOptions">
    /// 阶段熔断参数（docs/翻译流水线设计.md §5.2）：同一阶段连续失败达到阈值后暂停该阶段，
    /// 期间进入该阶段的段以 <see cref="SegmentDropReason.StagePaused"/> 丢弃。为 null 时用设计默认值（5 段 / 30s）。
    /// </param>
    /// <param name="speakTranslation">
    /// 是否播报译文音频（FR-407）：false 为不播报模式，翻译完成即进入 Completed，跳过合成与播放；
    /// 此时允许 <paramref name="synthesizers"/> 为空。
    /// </param>
    public SegmentScheduler(
        ISpeechRecognizer recognizer,
        ITranslator translator,
        IReadOnlyList<ISpeechSynthesizer> synthesizers,
        PlaybackQueue playbackQueue,
        SegmentTimeouts? timeouts = null,
        Func<TimeSpan>? clock = null,
        IEchoSuppressor? echoSuppressor = null,
        StageCircuitOptions? circuitOptions = null,
        bool speakTranslation = true)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(synthesizers);
        ArgumentNullException.ThrowIfNull(playbackQueue);

        if (synthesizers.Count == 0 && speakTranslation)
        {
            throw new ArgumentException("至少需要一个合成客户端（D-16：同一客户端不允许并行合成）。", nameof(synthesizers));
        }

        _speakTranslation = speakTranslation;

        var resolvedTimeouts = timeouts ?? SegmentTimeouts.Default;
        if (clock is null)
        {
            var stopwatch = Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }

        _playback = playbackQueue;
        _echoSuppressor = echoSuppressor;
        _circuit = new StageCircuitBreaker(circuitOptions);
        _recognition = new RecognitionStage(recognizer, resolvedTimeouts, _clock);
        _translation = new TranslationStage(translator, resolvedTimeouts, _clock);
        _synthesisStages = synthesizers.Select(client => new SynthesisStage(client, resolvedTimeouts, _clock)).ToArray();
        // 不播报模式允许合成池为空（FR-407）；SemaphoreSlim 的 maxCount 必须为正，故至少按 1 建。
        _synthesisGate = new SemaphoreSlim(_synthesisStages.Length, Math.Max(1, _synthesisStages.Length));

        for (var index = 0; index < _synthesisStages.Length; index++)
        {
            _freeSynthesizers.Enqueue(index);
        }
    }

    /// <summary>当前会话时间（单调时钟）。</summary>
    public TimeSpan Now => _clock();

    /// <summary>按提交顺序的段快照（含已终态的段），供日志、字幕与会话记录取用。</summary>
    public IReadOnlyList<Segment> Segments
    {
        get
        {
            lock (_sync)
            {
                return _segments.ToArray();
            }
        }
    }

    /// <summary>尚未到终态的段数。</summary>
    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _outstanding;
            }
        }
    }

    /// <summary>按 FR-404 丢弃的段数累计。</summary>
    public long BacklogDrops => Interlocked.Read(ref _backlogDrops);

    /// <summary>被回声抑制丢弃的段数累计（FR-107）。</summary>
    public int EchoSuppressedCount => EchoSuppressedByStrategy.Values.Sum();

    /// <summary>
    /// 按命中方案分别累计的回声抑制次数（FR-107、NFR-11）：需求 §5「同文本重复翻译次数为 0」的取证数据，
    /// M3 的会话日志直接取本快照即可，不在此处写盘（Core 不做 I/O）。
    /// </summary>
    public IReadOnlyDictionary<EchoSuppressionStrategy, int> EchoSuppressedByStrategy =>
        new Dictionary<EchoSuppressionStrategy, int>(_echoCounts);

    /// <summary>观测到的翻译最大并发（验证并发上限用）。</summary>
    public int MaxTranslationConcurrency => Volatile.Read(ref _maxTranslationActive);

    /// <summary>观测到的合成最大并发（等于合成客户端池大小）。</summary>
    public int MaxSynthesisConcurrency => Volatile.Read(ref _maxSynthesisActive);

    /// <summary>阶段熔断累计触发次数（FR-507、docs/翻译流水线设计.md §5.2）。</summary>
    public int CircuitBreakerTrips => _circuit.Trips;

    /// <summary>因阶段处于熔断暂停期而被丢弃的段数累计（docs/翻译流水线设计.md §5.2）。</summary>
    public long StagePausedDrops => Interlocked.Read(ref _stagePausedDrops);

    /// <summary>查询某阶段当前的暂停剩余时长；已过暂停期会在本次查询时恢复。</summary>
    public bool TryGetStagePause(PipelineStage stage, out TimeSpan remaining) =>
        _circuit.IsPaused(stage, _clock(), out remaining);

    /// <summary>
    /// 提交一段：立即返回，不等待任何阶段完成（NFR-07）。段音频必须是已统一的 16kHz / 单声道 / 16bit PCM（D-09）。
    /// 采集侧的有界段通道见 docs/翻译流水线设计.md §4.1，由 Desktop 采集适配层持有。
    /// </summary>
    public Segment Submit(Segment segment, ReadOnlyMemory<byte> pcm)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (pcm.IsEmpty)
        {
            throw new ArgumentException("段音频不能为空。", nameof(pcm));
        }

        Feed feed;
        lock (_sync)
        {
            feed = RegisterLocked(segment);
            feed.Task = Task.Run(() => RunAsync(feed, pcm.ToArray()));
        }

        return segment;
    }

    /// <summary>
    /// 提交一个「已识别」的送翻单元（提前送翻）：跳过识别阶段，直接把服务端终结文本作为唯一原文送翻译与合成。
    /// 段状态仍按 Captured → Recognizing → Recognized 推进（打点取送翻信号时刻与入队时刻），
    /// 识别阶段的熔断计数由识别协调器负责（它掌握识别任务），本方法只跑翻译与合成两段。
    /// </summary>
    /// <param name="segment">由识别协调器创建的段：PcmStart/PcmEnd 是其音频区间，PcmEnd 是 SL 起算点。</param>
    /// <param name="sourceText">服务端终结文本；空或仅标点的文本由调用方按 FR-206 过滤，不进来。</param>
    public Segment SubmitRecognized(Segment segment, string sourceText)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceText);

        Feed feed;
        lock (_sync)
        {
            feed = RegisterLocked(segment);
            var now = _clock();
            segment.Advance(SegmentState.Recognizing, segment.CommitTriggeredAt ?? now);
            segment.Advance(SegmentState.Recognized, now);
            segment.SetSourceText(sourceText);

            feed.Task = Task.Run(() => RunFromRecognizedAsync(feed));
        }

        return segment;
    }

    /// <summary>登记一个段的执行状态并占位「未到终态」，返回管理对象；调用方在锁外启动执行任务。</summary>
    private Feed RegisterLocked(Segment segment)
    {
        if (_feeds.ContainsKey(segment.Id))
        {
            throw new ArgumentException($"段 {segment.Id} 已提交。", nameof(segment));
        }

        if (_shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("调度器已停止，不能再提交段（FR-501）。");
        }

        var feed = new Feed(segment, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
        _feeds.Add(segment.Id, feed);
        _segments.Add(segment);
        _order.AddLast(feed);

        if (_outstanding++ == 0)
        {
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return feed;
    }

    /// <summary>
    /// 播放侧取到某段第一个数据帧并送入输出设备后调用：记录 SL 终点并登记该段播放起点。
    /// SL 始终取**写入设备**的会话时刻（需求 §2 的口径）；回声抑制的播放起点取
    /// <paramref name="audibleAt"/>（该帧预计可听时刻），避免把设备缓冲与输出延迟漏在窗口外（D-17）。
    /// </summary>
    /// <param name="segmentId">段 id。</param>
    /// <param name="audibleAt">首帧预计可听时刻（会话时钟）；为 null 时退回写入时刻（无输出延迟信息的调用方）。</param>
    public bool NotifySegmentPlaying(string segmentId, TimeSpan? audibleAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        PlaybackRecord? started = null;
        lock (_sync)
        {
            if (!_feeds.TryGetValue(segmentId, out var feed) || feed.Segment.State != SegmentState.Synthesizing)
            {
                return false;
            }

            var now = _clock();
            feed.Segment.Advance(SegmentState.Playing, now);
            feed.PlaybackStartedAt = now;
            feed.PlaybackAudibleStart = audibleAt ?? now;

            if (_echoSuppressor is not null)
            {
                // 先登记「进行中的播放」（终点暂取首帧时刻）：回声可能在播放尚未结束时就被切段并识别完成，
                // 若只等末帧再登记，策略 ① 会漏掉整个播放过程中的回声。末帧时会登记完整区间。
                started = new PlaybackRecord(
                    feed.Segment.SourceText ?? string.Empty,
                    feed.Segment.TranslatedText ?? string.Empty,
                    feed.PlaybackAudibleStart.Value,
                    feed.PlaybackAudibleStart.Value);
            }
        }

        if (started is { } record)
        {
            _echoSuppressor!.RegisterPlayback(record);
        }

        return true;
    }

    /// <summary>
    /// 播放侧写完某段最后一帧后调用：段进入 Completed、记录结束时刻，并登记完整播放区间。
    /// 区间终点取 <paramref name="audibleAt"/>（末帧播完的可听时刻），保证窗口覆盖到真实出声结束。
    /// </summary>
    public bool NotifySegmentPlayed(string segmentId, TimeSpan? audibleAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        PlaybackRecord? completed = null;
        lock (_sync)
        {
            if (!_feeds.TryGetValue(segmentId, out var feed) || feed.Segment.State != SegmentState.Playing)
            {
                return false;
            }

            var now = _clock();
            feed.Segment.Advance(SegmentState.Completed, now);

            if (_echoSuppressor is not null)
            {
                // 终点取「末帧播完」的可听时刻；首帧起点的可听时间在 NotifySegmentPlaying 已登记。
                completed = new PlaybackRecord(
                    feed.Segment.SourceText ?? string.Empty,
                    feed.Segment.TranslatedText ?? string.Empty,
                    feed.PlaybackAudibleStart ?? feed.PlaybackStartedAt ?? now,
                    audibleAt ?? now);
            }

            SettleLocked(feed);
        }

        if (completed is { } record)
        {
            _echoSuppressor!.RegisterPlayback(record);
        }

        return true;
    }

    /// <summary>等待所有已提交段到达终态（测试与诊断入口用），不参与生产播报路径。</summary>
    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return _outstanding == 0 ? Task.CompletedTask : _idle.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>停止会话（FR-501）：取消全部在飞请求，未完成的段以 <see cref="SegmentDropReason.SessionStopped"/> 结束。</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_shutdown.IsCancellationRequested)
        {
            _shutdown.Cancel();
        }

        Task[] tasks;
        lock (_sync)
        {
            tasks = _feeds.Values.Select(feed => feed.Task).OfType<Task>().ToArray();
        }

        foreach (var segmentId in _playback.Clear())
        {
            DropSegmentById(segmentId, SegmentDropReason.SessionStopped, "会话停止（FR-501）。");
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        _shutdown.Dispose();
        _recognitionGate.Dispose();
        _translationGate.Dispose();
        _synthesisGate.Dispose();
    }

    private async Task RunAsync(Feed feed, byte[] pcm)
    {
        var segment = feed.Segment;
        var token = feed.Cancellation.Token;

        try
        {
            var sourceText = await RecognizeAsync(feed, pcm, token);
            RecordStageOutcome(PipelineStage.Recognition, segment);
            if (segment.State == SegmentState.Dropped)
            {
                return;
            }

            segment.Advance(SegmentState.Recognized, _clock());
            if (!Segment.HasTranslatableText(sourceText))
            {
                DropIfRunning(segment, SegmentDropReason.EmptyText, "识别文本为空或仅标点（FR-206）。");
                return;
            }

            segment.SetSourceText(sourceText);
            await ContinueAsync(feed, sourceText, token);
        }
        catch (OperationCanceledException)
        {
            // 会话停止或该段被积压丢弃：终态已由取消方写入，这里只保证不再继续。
            DropIfRunning(segment, SegmentDropReason.SessionStopped, "会话已取消（FR-501）。");
        }
        finally
        {
            FinishFeeding(feed);
        }
    }

    /// <summary>提前送翻路径：段在提交时已是 Recognized（原文由识别协调器写入），直接跑翻译与合成。</summary>
    private async Task RunFromRecognizedAsync(Feed feed)
    {
        var segment = feed.Segment;
        var token = feed.Cancellation.Token;

        try
        {
            await ContinueAsync(feed, segment.SourceText ?? string.Empty, token);
        }
        catch (OperationCanceledException)
        {
            DropIfRunning(segment, SegmentDropReason.SessionStopped, "会话已取消（FR-501）。");
        }
        finally
        {
            FinishFeeding(feed);
        }
    }

    /// <summary>识别之后的两段（翻译 → 合成），两条提交路径共用。</summary>
    private async Task ContinueAsync(Feed feed, string sourceText, CancellationToken token)
    {
        var segment = feed.Segment;
        if (IsEcho(sourceText, segment))
        {
            return;
        }

        var translatedText = await TranslateAsync(segment, sourceText, token);
        RecordStageOutcome(PipelineStage.Translation, segment);
        if (segment.State == SegmentState.Dropped)
        {
            return;
        }

        segment.Advance(SegmentState.Translated, _clock());
        segment.SetTranslatedText(translatedText);

        if (!_speakTranslation)
        {
            // 不播报模式（FR-407）：不调用 TTS、不进播放队列，译文产出即完成；SL 无播放打点。
            segment.Advance(SegmentState.Completed, _clock());
            return;
        }

        await SynthesizeAsync(feed, translatedText, token);
    }

    /// <summary>
    /// 在「识别完成 → 投递翻译」之间判定回声（FR-107、D-17）：命中即丢弃并计入命中方案，
    /// 不产生翻译与合成调用。判定所需的时间基准是段的 <see cref="Segment.PcmEnd"/>，与播放登记同一会话时钟。
    /// </summary>
    private bool IsEcho(string sourceText, Segment segment)
    {
        if (_echoSuppressor is null)
        {
            return false;
        }

        var decision = _echoSuppressor.Evaluate(sourceText, segment.PcmEnd);
        if (!decision.IsEcho)
        {
            return false;
        }

        var strategy = decision.Strategy ?? EchoSuppressionStrategy.PlaybackWindow;
        _echoCounts.AddOrUpdate(strategy, 1, static (_, count) => count + 1);
        DropIfRunning(
            segment,
            SegmentDropReason.EchoSuppressed,
            $"回声抑制命中（{Describe(strategy)}，FR-107）：该段采集结束时刻落在已播区间内，或文本与已播内容高度相似。");

        // E-9：用同一次判定结果写只读命中方案（仅在本段确实被丢弃时写，重复写由段自身抛异常）。
        if (segment.State == SegmentState.Dropped && segment.DropReason == SegmentDropReason.EchoSuppressed)
        {
            segment.MarkEchoStrategy(strategy);
        }

        return true;
    }

    private static string Describe(EchoSuppressionStrategy strategy) => strategy switch
    {
        EchoSuppressionStrategy.PlaybackWindow => "策略①播放时间窗",
        EchoSuppressionStrategy.TextSimilarity => "策略②文本相似度",
        _ => strategy.ToString(),
    };

    private async Task<string> RecognizeAsync(Feed feed, byte[] pcm, CancellationToken token)
    {
        if (RejectIfStagePaused(feed.Segment, PipelineStage.Recognition))
        {
            return string.Empty;
        }

        await _recognitionGate.WaitAsync(token);
        try
        {
            return await _recognition.RunAsync(feed.Segment, AsStream(pcm), token);
        }
        finally
        {
            _recognitionGate.Release();
        }
    }

    private async Task<string> TranslateAsync(Segment segment, string sourceText, CancellationToken token)
    {
        if (RejectIfStagePaused(segment, PipelineStage.Translation))
        {
            return string.Empty;
        }

        await _translationGate.WaitAsync(token);
        UpdateMax(ref _maxTranslationActive, Interlocked.Increment(ref _translationActive));
        try
        {
            return await _translation.RunAsync(segment, sourceText, token);
        }
        finally
        {
            Interlocked.Decrement(ref _translationActive);
            _translationGate.Release();
        }
    }

    private async Task SynthesizeAsync(Feed feed, string translatedText, CancellationToken token)
    {
        if (RejectIfStagePaused(feed.Segment, PipelineStage.Synthesis))
        {
            return;
        }

        await _synthesisGate.WaitAsync(token);
        var index = -1;
        UpdateMax(ref _maxSynthesisActive, Interlocked.Increment(ref _synthesisActive));
        try
        {
            if (!_freeSynthesizers.TryDequeue(out index))
            {
                throw new InvalidOperationException("合成客户端池状态不一致：无空闲客户端。");
            }

            await _synthesisStages[index].RunAsync(
                feed.Segment,
                translatedText,
                (frame, _) =>
                {
                    EmitFrame(feed, frame);
                    return ValueTask.CompletedTask;
                },
                token);

            RecordStageOutcome(PipelineStage.Synthesis, feed.Segment);
        }
        finally
        {
            if (index >= 0)
            {
                _freeSynthesizers.Enqueue(index);
            }

            Interlocked.Decrement(ref _synthesisActive);
            _synthesisGate.Release();
        }
    }

    /// <summary>
    /// 阶段入口的熔断检查（docs/翻译流水线设计.md §5.2）：暂停期内直接丢段，不占用阶段闸门，
    /// 避免暂停结束后补处理历史段（D-02）。
    /// </summary>
    private bool RejectIfStagePaused(Segment segment, PipelineStage stage)
    {
        if (!_circuit.IsPaused(stage, _clock(), out var remaining))
        {
            return false;
        }

        Interlocked.Increment(ref _stagePausedDrops);
        DropIfRunning(
            segment,
            SegmentDropReason.StagePaused,
            $"{stage.ToDisplayName()}阶段连续失败触发熔断（FR-507），暂停中（剩余 {remaining.TotalMilliseconds:F0}ms）："
            + "该段不处理，恢复后只处理新段（D-02）。");
        return true;
    }

    /// <summary>
    /// 把阶段完成后的段状态折算成熔断计数：只有阶段自身的失败原因计入连续失败；
    /// 会话取消、积压丢弃、回声抑制等与阶段健康无关的终态不改计数（§5.2）。
    /// </summary>
    private void RecordStageOutcome(PipelineStage stage, Segment segment)
    {
        if (segment.State != SegmentState.Dropped)
        {
            _circuit.RecordSuccess(stage);
            return;
        }

        if (segment.DropReason == FailureReasonOf(stage))
        {
            _circuit.RecordFailure(stage, _clock());
        }
    }

    private static SegmentDropReason FailureReasonOf(PipelineStage stage) => stage switch
    {
        PipelineStage.Recognition => SegmentDropReason.RecognitionFailed,
        PipelineStage.Translation => SegmentDropReason.TranslationFailed,
        _ => SegmentDropReason.SynthesisFailed,
    };

    /// <summary>合成产出的帧：轮到该段时直接进播放队列，否则先按序缓存（等价于下一段预取）。</summary>
    private void EmitFrame(Feed feed, ReadOnlyMemory<byte> frame)
    {
        lock (_sync)
        {
            if (feed.Dropped || feed.FeedingDone || Segment.IsTerminal(feed.Segment.State))
            {
                return;
            }

            if (!ReferenceEquals(_order.First?.Value, feed))
            {
                feed.Buffered.Add(frame.ToArray());
                return;
            }

            _backlogVictims.AddRange(_playback.Append(feed.Segment.Id, frame));
        }

        CancelBacklogVictims();
    }

    /// <summary>该段的音频要么已全部入队、要么已失败/丢弃：补齐播放队列的结束标记并放行后续段。</summary>
    private void FinishFeeding(Feed feed)
    {
        lock (_sync)
        {
            if (feed.FeedingDone)
            {
                return;
            }

            feed.FeedingDone = true;
            _playback.Complete(feed.Segment.Id);

            if (Segment.IsTerminal(feed.Segment.State))
            {
                feed.Buffered.Clear();
                SettleLocked(feed);
            }

            FlushOrderLocked();
        }

        CancelBacklogVictims();
    }

    /// <summary>按提交顺序放行：把新队头已缓存的帧补入播放队列，并跳过已结束的段。</summary>
    private void FlushOrderLocked()
    {
        while (_order.First is { } node)
        {
            var head = node.Value;
            if (head.Dropped)
            {
                _order.RemoveFirst();
                continue;
            }

            if (head.Buffered.Count > 0)
            {
                foreach (var frame in head.Buffered)
                {
                    _backlogVictims.AddRange(_playback.Append(head.Segment.Id, frame));
                }

                head.Buffered.Clear();
            }

            if (head.FeedingDone)
            {
                // 结束标记必须在「该段真正入队之后」补一次：段可能在被放行前就已合成完毕，
                // 那时队列里还没有它的条目，早先的 Complete 会落空。
                _playback.Complete(head.Segment.Id);
                _order.RemoveFirst();
                continue;
            }

            break;
        }
    }

    private void CancelBacklogVictims()
    {
        string[] victims;
        lock (_sync)
        {
            if (_backlogVictims.Count == 0)
            {
                return;
            }

            victims = _backlogVictims.ToArray();
            _backlogVictims.Clear();
        }

        foreach (var segmentId in victims)
        {
            DropSegmentById(segmentId, SegmentDropReason.PlaybackBacklog, "待播积压超过上限（FR-404）：丢最旧未开播段并取消合成。");
        }
    }

    private void DropSegmentById(string segmentId, SegmentDropReason reason, string detail)
    {
        Feed? feed;
        lock (_sync)
        {
            if (!_feeds.TryGetValue(segmentId, out feed) || Segment.IsTerminal(feed.Segment.State))
            {
                return;
            }

            feed.Dropped = true;
            feed.Segment.Drop(reason, _clock(), detail);
            if (reason == SegmentDropReason.PlaybackBacklog)
            {
                Interlocked.Increment(ref _backlogDrops);
            }

            feed.Buffered.Clear();
            SettleLocked(feed);
            FlushOrderLocked();
        }

        feed.Cancellation.Cancel();
        CancelBacklogVictims();
    }

    private void SettleLocked(Feed feed)
    {
        if (feed.Settled)
        {
            return;
        }

        feed.Settled = true;
        for (var node = _order.First; node is not null; node = node.Next)
        {
            if (ReferenceEquals(node.Value, feed))
            {
                _order.Remove(node);
                break;
            }
        }

        if (--_outstanding == 0)
        {
            _idle.TrySetResult();
        }
    }

    private void DropIfRunning(Segment segment, SegmentDropReason reason, string detail)
    {
        lock (_sync)
        {
            if (!Segment.IsTerminal(segment.State))
            {
                segment.Drop(reason, _clock(), detail);
            }
        }
    }

    private static void UpdateMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> AsStream(byte[] pcm)
    {
        await Task.CompletedTask;
        yield return pcm;
    }

    /// <summary>一段在调度器中的执行状态。</summary>
    private sealed class Feed
    {
        public Feed(Segment segment, CancellationTokenSource cancellation)
        {
            Segment = segment;
            Cancellation = cancellation;
        }

        public Segment Segment { get; }

        public CancellationTokenSource Cancellation { get; }

        /// <summary>合成产出但尚未轮到入队的帧（按提交顺序等待）。</summary>
        public List<byte[]> Buffered { get; } = new();

        public bool Dropped { get; set; }

        public bool FeedingDone { get; set; }

        public bool Settled { get; set; }

        /// <summary>该段首帧送入输出设备的会话时刻（播放起点），由播放侧通知写入。</summary>
        public TimeSpan? PlaybackStartedAt { get; set; }

        /// <summary>该段首帧的预计可听时刻（回声抑制播放窗口的起点，含设备缓冲与输出延迟）。</summary>
        public TimeSpan? PlaybackAudibleStart { get; set; }

        public Task? Task { get; set; }
    }
}
