using System.Diagnostics;
using System.Threading.Channels;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Pipeline;

/// <summary>提前送翻的参数（docs/翻译流水线设计.md「提前送翻」）。</summary>
public sealed record EarlyCommitOptions
{
    public static EarlyCommitOptions Default { get; } = new();

    /// <summary>服务端断句静音阈值（<c>max_sentence_silence</c>，200–6000ms）：送翻信号由它产生。</summary>
    public int MaxSentenceSilenceMs { get; init; } = 400;

    /// <summary>音频级上限：同一送翻单元累计送入的音频达到该时长仍无终结事件，就截断音频强制收尾。</summary>
    public TimeSpan MaxUtterance { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>会话停止时等待尾段终结的上限（与既有停止宽限同量级）。</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>一次送帧的字节数：20ms = 640 字节（与 <see cref="CaptureSegmentFeed.FrameBytes"/> 一致）。</summary>
    public int FrameBytes { get; init; } = CaptureSegmentFeed.FrameBytes;
}

/// <summary>
/// 一个送翻单元：服务端断句产生的原文 + 它在采集音频流上的区间。
/// <see cref="PcmEnd"/> 是「源语音结束」的估计值（终结事件回推断句静音阈值），也是段级 SL 的起算点。
/// </summary>
/// <param name="Text">终结文本（完整句）。</param>
/// <param name="SentenceId">服务端句子序号；强制截断产生的尾段为 -1。</param>
/// <param name="PcmStart">单元音频起点（上一个单元结束处）。</param>
/// <param name="PcmEnd">单元音频终点估计（源语音结束）。</param>
/// <param name="TriggeredAt">送翻信号产生的会话时刻（终结事件到达）。</param>
/// <param name="Forced">是否由本地强制截断/停止冲刷/按句分摊产生（由 <paramref name="AudioOrigin"/> 唯一决定）。</param>
/// <param name="AudioOrigin">单元音频区间的来源，导出 <c>pcmEndBasis</c> 的唯一依据（E-8）。</param>
public sealed record RecognizedUtterance(
    string Text,
    int SentenceId,
    TimeSpan PcmStart,
    TimeSpan PcmEnd,
    TimeSpan TriggeredAt,
    bool Forced,
    SegmentAudioOrigin AudioOrigin = SegmentAudioOrigin.ServerSentenceEnd);

/// <summary>
/// 提前送翻协调器（docs/翻译流水线设计.md「提前送翻」）：把采集音频持续送进同一个识别任务，
/// 用服务端 <c>sentence_end</c> 作为送翻信号，一个单元产生一个段，交给管线跳过识别阶段直接翻译。
///
/// - **断句口径统一到服务端**：本地 VAD 不再切段、不再逐段建任务；音频按 20ms 帧持续推送。
/// - **10 秒上限落在音频上**：同一单元累计送入音频满 <see cref="EarlyCommitOptions.MaxUtterance"/>
///   仍无终结事件时，先停送音频再 <c>finish-task</c>，用识别器返回的终结文本送翻（不使用中间结果）；
///   随后在同一连接上重开任务继续识别。
/// - **停止**：会话停止时同样走 <c>finish-task</c>，把尚未成句的尾段作为最后一个单元送翻，
///   与既有「停止时 Flush 开口段」的语义对应（Q-14）：区别只是尾段由服务端终结文本决定，而不是 VAD 的静音判定。
/// - **定稿文本按句拆分**：强制截断与停止尾段拿回的是「一整块」定稿文本（含 finish-task 冲刷出的 sentence_end），
///   可能包含两三句；这里用 <see cref="SentenceTextSplitter"/> 按句末标点拆成多个送翻单元（一条字幕一句话，
///   截断点不落在句中），拆出的每句仍是服务端原文，音频区间按字数比例分配，额外翻译调用计入 <see cref="SplitUnits"/>。
///   运行中的自然断句（<c>sentence_end</c>）路径不拆分。
///
/// 时间口径：<see cref="RecognizedUtterance.PcmEnd"/> 取「终结事件到达时已送出的音频偏移 − 断句静音阈值」，
/// 即服务端判定语音结束的位置估计；因此段级 SL（源语音结束 → 首帧译文）会略偏小（漏掉网络与处理延迟）。
/// 真实音频边界与估计值的差随实际停顿长度变化，属于已知近似，见设计文档。
/// </summary>
public sealed class EarlyCommitCoordinator : IAsyncDisposable
{
    /// <summary>送帧队列容量（20ms × 50 = 1s）：积压时丢最旧帧，不追补（D-02）。</summary>
    private const int FrameQueueCapacity = 50;

    private readonly IStreamingSpeechRecognizer _recognizer;
    private readonly EarlyCommitOptions _options;
    private readonly Func<TimeSpan> _clock;
    private readonly Action<RecognizedUtterance> _onUtterance;
    private readonly Channel<byte[]> _frames;

    private readonly TaskCompletionSource _stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly double _frameMs;
    private readonly object _sync = new();

    private Task? _run;
    private double _unitStartMs;
    private long _sentFrames;
    private long _units;
    private long _splitUnits;
    private long _forcedTruncations;
    private long _droppedFrames;
    private long _sessions;
    private long _finishTimeouts;
    private Exception? _failure;

    /// <param name="recognizer">流式识别客户端（提前送翻路径）。</param>
    /// <param name="options">断句阈值、10s 上限与停止宽限。</param>
    /// <param name="onUtterance">送翻单元回调：调用方在此创建段并提交管线（应快速返回，不做 I/O）。</param>
    /// <param name="clock">会话单调时钟，段的 PcmStart/PcmEnd 与它同源（FR-702）。</param>
    public EarlyCommitCoordinator(
        IStreamingSpeechRecognizer recognizer,
        EarlyCommitOptions options,
        Action<RecognizedUtterance> onUtterance,
        Func<TimeSpan>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onUtterance);

        _recognizer = recognizer;
        _options = options;
        _onUtterance = onUtterance;

        if (clock is null)
        {
            var stopwatch = Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }

        _frameMs = _options.FrameBytes / 32.0; // 16kHz/16bit 单声道：32 字节/毫秒
        _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(FrameQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>已产出的送翻单元数（含强制截断的尾段）。</summary>
    public long Units => Interlocked.Read(ref _units);

    /// <summary>因 10s 音频上限或会话停止而强制终结的次数。</summary>
    public long ForcedTruncations => Interlocked.Read(ref _forcedTruncations);

    /// <summary>强制截断/停止尾段按句拆分后额外产出的送翻单元数（每多一句 +1，即额外翻译调用数）。</summary>
    public long SplitUnits => Interlocked.Read(ref _splitUnits);

    /// <summary>因送帧队列满被丢弃的帧数（20ms/帧）。</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>已开启的识别任务数（10s 截断会重开任务，连接复用）。</summary>
    public long Sessions => Interlocked.Read(ref _sessions);

    /// <summary>finish-task 等待超时的次数。</summary>
    public long FinishTimeouts => Interlocked.Read(ref _finishTimeouts);

    /// <summary>识别链路失败原因；正常为 null。</summary>
    public Exception? Failure => _failure;

    /// <summary>采集线程调用：把一帧 16kHz/16bit 单声道 PCM 交给协调器。不阻塞（队列满时丢最旧帧）。</summary>
    public void Accept(ReadOnlyMemory<byte> frame)
    {
        if (frame.IsEmpty)
        {
            return;
        }

        // 有界通道用 Wait 模式，TryWrite 在满时会失败：按 D-02 丢当前帧并计数，绝不阻塞采集线程。
        if (!_frames.Writer.TryWrite(frame.ToArray()))
        {
            Interlocked.Increment(ref _droppedFrames);
        }
    }

    /// <summary>启动识别循环（后台任务）。重复调用无副作用。</summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _run ??= Task.Run(() => RunCoreAsync(cancellationToken));
            return _run;
        }
    }

    /// <summary>
    /// 会话停止：不再接收新帧，结束当前识别任务并把尚未成句的尾段送翻（有界宽限）。
    /// 返回时所有能送翻的单元都已通过回调送出。
    /// </summary>
    public async Task StopAsync()
    {
        _frames.Writer.TryComplete();
        _stopSignal.TrySetResult();

        var run = _run;
        if (run is null)
        {
            return;
        }

        try
        {
            await run.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _failure ??= ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _frames.Writer.TryComplete();
        _stopSignal.TrySetResult();

        if (_run is { } run)
        {
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 停止阶段的异常已记录在 Failure，不向调用方抛出（FR-501）。
            }
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_stopSignal.Task.IsCompleted)
        {
            IStreamingRecognitionSession session;
            try
            {
                session = await _recognizer.StartStreamingSessionAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _sessions);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _failure ??= ex;
                return;
            }

            SessionExit exit;
            await using (session)
            {
                exit = await RunSessionAsync(session, cancellationToken).ConfigureAwait(false);
            }

            switch (exit)
            {
                case SessionExit.Truncated:
                    // 10s 上限：同一连接上重开任务继续识别，音频区间连续。
                    continue;
                case SessionExit.Stopped:
                case SessionExit.Ended:
                    return;
                default:
                    _failure ??= session.Failure;
                    return;
            }
        }
    }

    /// <summary>
    /// 跑一个识别任务：并行送帧与收单元，直到收到单元、被截断、被停止或会话结束。
    /// </summary>
    private async Task<SessionExit> RunSessionAsync(
        IStreamingRecognitionSession session,
        CancellationToken cancellationToken)
    {
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var truncate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sender = SendLoopAsync(session, sendCts.Token);
        var watchdog = WatchdogAsync(truncate, watchdogCts.Token);
        // 收单元不接取消令牌：会话停止时 intake 先被取消，若这里跟着取消，finish-task 冲刷出的
        // 那条 sentence_end（服务端终结文本）会被丢掉——真实取证里表现为「停止后没有尾段」。
        var waitUnit = session.WaitForUnitAsync(CancellationToken.None);
        var exit = SessionExit.Ended;

        try
        {
            while (true)
            {
                var completed = await Task.WhenAny(waitUnit, sender, truncate.Task, _stopSignal.Task).ConfigureAwait(false);

                // 截断/停止优先于送帧任务结束：送帧循环是被它们的取消信号唤醒的。
                if (truncate.Task.IsCompleted)
                {
                    exit = SessionExit.Truncated;
                    break;
                }

                if (_stopSignal.Task.IsCompleted)
                {
                    exit = SessionExit.Stopped;
                    break;
                }

                if (completed == sender)
                {
                    // 送帧任务结束只有三种来源：帧队列被关闭（停止/释放）、停止取消（intake）或送帧异常。
                    // 帧队列关闭即「不会再有音频」，按停止收尾，把尚未成句的尾段补送翻。
                    exit = !sender.IsFaulted && session.Failure is null ? SessionExit.Stopped : SessionExit.Failed;
                    break;
                }

                var unit = await waitUnit.ConfigureAwait(false);
                if (unit is null)
                {
                    exit = session.Failure is null ? SessionExit.Ended : SessionExit.Failed;
                    break;
                }

                EmitUnit(unit.Text, unit.SentenceId, EstimateEndMs(), SegmentAudioOrigin.ServerSentenceEnd);
                waitUnit = session.WaitForUnitAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            exit = SessionExit.Stopped;
        }
        catch (Exception ex)
        {
            _failure ??= ex;
            exit = SessionExit.Failed;
        }
        finally
        {
            // 只让送帧循环退出，不取消在飞的 SendAsync：取消它会把 WebSocket 整条中止，
            // 随后的 finish-task（尾段送翻）必然失败（真实取证中表现为「连接尚未建立或已关闭」）。
            sendCts.Cancel();
            watchdogCts.Cancel();
            try
            {
                await sender.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 送帧失败的根因已在 session.Failure 或 exit 中体现。
            }

            try
            {
                await watchdog.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 看门狗随会话结束被取消，属正常。
            }
        }

        if (exit is SessionExit.Stopped or SessionExit.Truncated)
        {
            // 尾段：把尚未成句的内容用服务端终结文本补成最后一个单元（不使用中间结果）。
            // 截断/停止时 finish-task 冲刷出的定稿文本可能包含两三句（真实取证：10s 截断点回吐整块），
            // 无论它走「先到的 sentence_end」还是「尾段文本」，都按句拆分，避免一条字幕里出现多句。
            var tail = await FinishWithGraceAsync(session, exit).ConfigureAwait(false);
            var pending = await TakePendingUnitAsync(waitUnit).ConfigureAwait(false);
            if (pending is not null)
            {
                // 截断信号与 sentence_end 同时到达：先到的那条单元不能因为等待任务被遗弃而丢掉。
                EmitUnit(pending.Text, pending.SentenceId, EstimateEndMs(), SegmentAudioOrigin.ServerSentenceEnd, splitSentences: true);
            }

            // 即使尾段为空也走一次 EmitUnit：它负责把单元音频起点推进到截断点，
            // 否则 10s 看门狗会在同一连接的新任务上立即再次触发（截断 → 新任务 → 立即截断的热循环）。
            EmitUnit(
                tail,
                sentenceId: -1,
                SentAudioMs(),
                exit == SessionExit.Stopped ? SegmentAudioOrigin.StopFlush : SegmentAudioOrigin.ForcedTruncation,
                splitSentences: true);
        }

        return exit;
    }

    /// <summary>截断/停止时可能有一条单元正好到达：短暂等待它，避免同一句被尾段重复或直接丢掉。</summary>
    private static async Task<RecognitionUnit?> TakePendingUnitAsync(Task<RecognitionUnit?> waitUnit)
    {
        if (waitUnit.IsCompleted)
        {
            return waitUnit.IsCompletedSuccessfully ? waitUnit.Result : null;
        }

        var finished = await Task.WhenAny(waitUnit, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        return finished == waitUnit && waitUnit.IsCompletedSuccessfully ? waitUnit.Result : null;
    }

    private async Task SendLoopAsync(IStreamingRecognitionSession session, CancellationToken cancellationToken)
    {
        // SendAsync 故意不接 cancellationToken：取消在飞的 WebSocket 发送会中止整条连接，
        // 使随后的 finish-task 失败；这里只在发送前检查取消，把连接完好地留给尾段终结。
        while (!cancellationToken.IsCancellationRequested
               && await _frames.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!cancellationToken.IsCancellationRequested && _frames.Reader.TryRead(out var frame))
            {
                try
                {
                    await session.SendAsync(frame, CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // 会话已终结：剩余帧留给下一个任务（10s 截断重开时音频不丢）。
                    return;
                }

                Interlocked.Increment(ref _sentFrames);
            }
        }
    }

    /// <summary>音频级看门狗：同一单元累计送入音频达到上限仍无终结事件，就请求截断。</summary>
    private async Task WatchdogAsync(TaskCompletionSource truncate, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                if (SentAudioMs() - UnitStartMs() >= _options.MaxUtterance.TotalMilliseconds)
                {
                    truncate.TrySetResult();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 会话结束时的正常退出。
        }
    }

    private async Task<string> FinishWithGraceAsync(IStreamingRecognitionSession session, SessionExit exit)
    {
        var grace = exit == SessionExit.Stopped ? _options.StopGrace : _options.MaxUtterance;
        using var timeout = new CancellationTokenSource(grace);
        try
        {
            return await session.FinishAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _finishTimeouts);
            return string.Empty;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _finishTimeouts);
            _failure ??= ex;
            return string.Empty;
        }
    }

    /// <summary>
    /// 送翻单元的音频终点估计：终结事件到达时已送出的音频偏移回推断句静音阈值。
    /// 强制截断时直接用截断点（真实音频边界）。
    /// </summary>
    private double EstimateEndMs()
    {
        var sent = SentAudioMs();
        var start = UnitStartMs();
        if (sent <= start)
        {
            return start + 1;
        }

        var estimated = sent - _options.MaxSentenceSilenceMs;
        return Math.Clamp(estimated, start, sent);
    }

    /// <summary>
    /// 产出一个送翻单元：推进单元音频区间，过滤不可翻译文本（FR-206），回调给管线。
    /// 单元音频区间连续：下一个单元从本单元终点开始（句间静音计入下一个单元）。
    ///
    /// <paramref name="origin"/> 是单元音频区间的来源（E-8）：自然断句为 <c>ServerSentenceEnd</c>，
    /// 10s 截断为 <c>ForcedTruncation</c>，停止冲刷为 <c>StopFlush</c>；被拆成多句时统一记为 <c>SplitShare</c>
    /// （此时每句的 <c>PcmEnd</c> 是按字数分摊的估计值，SL 不代表真实延迟）。
    /// </summary>
    private void EmitUnit(string text, int sentenceId, double endMs, SegmentAudioOrigin origin, bool splitSentences = false)
    {
        double startMs;
        lock (_sync)
        {
            startMs = _unitStartMs;
            var resolvedEnd = Math.Max(endMs, startMs + 1);
            _unitStartMs = resolvedEnd;
            endMs = resolvedEnd;
        }

        var trimmed = text.Trim();
        if (!Segment.HasTranslatableText(trimmed))
        {
            // 空尾段不产出单元：服务端在 finish-task 时已经把该句作为 sentence_end 送出（不重复送翻）。
            // 但调用方仍需走到这里，让单元音频起点推进到截断点，避免看门狗空转。
            Interlocked.Increment(ref _forcedTruncations);
            return;
        }

        if (origin is SegmentAudioOrigin.ForcedTruncation or SegmentAudioOrigin.StopFlush)
        {
            Interlocked.Increment(ref _forcedTruncations);
        }

        IReadOnlyList<string> pieces = [trimmed];
        if (splitSentences)
        {
            var split = SentenceTextSplitter.Split(trimmed);
            if (split.Count > 1)
            {
                pieces = split;
                Interlocked.Add(ref _splitUnits, split.Count - 1);
            }
        }

        // 拆出的每一句按字符数分配原单元的音频区间（区间仍连续、不重叠，供段级 SL 与取证检查使用）。
        var totalWeight = 0;
        foreach (var piece in pieces)
        {
            totalWeight += Math.Max(1, piece.Length);
        }

        var pieceOrigin = pieces.Count > 1 ? SegmentAudioOrigin.SplitShare : origin;
        var forced = pieceOrigin is not SegmentAudioOrigin.LocalVad
            and not SegmentAudioOrigin.ServerSentenceEnd;

        var span = endMs - startMs;
        var cursor = startMs;
        var consumed = 0;
        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];
            consumed += Math.Max(1, piece.Length);
            var pieceEnd = index == pieces.Count - 1
                ? endMs
                : startMs + (span * consumed / totalWeight);
            pieceEnd = Math.Max(pieceEnd, cursor + 1);
            var pieceStart = cursor;
            cursor = pieceEnd;

            Interlocked.Increment(ref _units);
            try
            {
                _onUtterance(new RecognizedUtterance(
                    piece,
                    sentenceId,
                    TimeSpan.FromMilliseconds(pieceStart),
                    TimeSpan.FromMilliseconds(pieceEnd),
                    _clock(),
                    forced,
                    pieceOrigin));
            }
            catch (Exception ex)
            {
                // 提交管线失败（调度器已停止等）：识别继续，异常留待会话层读取。
                _failure ??= ex;
            }
        }
    }

    private double SentAudioMs() => Interlocked.Read(ref _sentFrames) * _frameMs;

    private double UnitStartMs()
    {
        lock (_sync)
        {
            return _unitStartMs;
        }
    }

    private enum SessionExit
    {
        /// <summary>10s 音频上限触发，需要重开任务继续识别。</summary>
        Truncated,

        /// <summary>会话停止请求。</summary>
        Stopped,

        /// <summary>识别任务自然结束（服务端终结或连接关闭）。</summary>
        Ended,

        /// <summary>识别任务失败。</summary>
        Failed,
    }
}
