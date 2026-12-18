using System.Text;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Diagnostics;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Session;

/// <summary>
/// 会话日志观测器（FR-701、NFR-11）：每 250ms 读一次调度器的段快照与播放队列计数，
/// 把「切句产出、段状态迁移、阶段耗时/失败原因、待播积压与丢弃、采集心跳」写进运行日志。
///
/// 为什么不直接在管线和采集回调里写日志：
/// 采集回调是实时音频热路径，<c>WasapiSpeechCapture</c> 的职责只有转换与入环形缓冲，不引入任何 I/O；
/// 这里用独立轮询线程读取**已有**的单调时钟打点，既不改动音频管线行为，也不会让日志拖慢回调。
/// 段的状态迁移可能因 250ms 轮询被合并，但终态行会打印完整阶段耗时链，信息不丢。
/// </summary>
internal sealed class SessionLogObserver : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BacklogWarnAudio = TimeSpan.FromSeconds(2.5);

    private readonly string _sessionId;
    private readonly SegmentScheduler _scheduler;
    private readonly PlaybackQueue _queue;
    private readonly CaptureSegmentFeed _feed;
    private readonly Func<ISpeechCapture?> _capture;
    private readonly Func<WasapiPcmPlayer?> _player;
    private readonly Func<int> _captureRecoveries;
    private readonly Func<long> _framesWritten;
    private readonly Func<TimeSpan> _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, SegmentState> _states = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);

    private Task? _task;
    private bool _disposed;
    private bool _firstCallbackLogged;
    private long _lastBacklogDrops;
    private long _lastStagePausedDrops;
    private long _lastEvicted;
    private long _lastCallbacks;
    private long _lastDeviceBytes;
    private long _lastDroppedBytes;
    private long _lastFrames;
    private long _lastUnderruns;
    private long _lastRecoveries;
    private TimeSpan _lastHeartbeatAt;
    private bool _backlogWarningActive;

    public SessionLogObserver(
        string sessionId,
        SegmentScheduler scheduler,
        PlaybackQueue queue,
        CaptureSegmentFeed feed,
        Func<ISpeechCapture?> capture,
        Func<WasapiPcmPlayer?> player,
        Func<int> captureRecoveries,
        Func<long> framesWritten,
        Func<TimeSpan> clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(captureRecoveries);
        ArgumentNullException.ThrowIfNull(framesWritten);
        ArgumentNullException.ThrowIfNull(clock);

        _sessionId = sessionId;
        _scheduler = scheduler;
        _queue = queue;
        _feed = feed;
        _capture = capture;
        _player = player;
        _captureRecoveries = captureRecoveries;
        _framesWritten = framesWritten;
        _clock = clock;

        var backlog = _queue.PendingSegments;
        var pendingAudio = _queue.PendingAudio;
        RuntimeLog.Info(
            LogArea.Pipeline,
            $"[{_sessionId}] 日志观测启动：段轮询 {PollInterval.TotalMilliseconds:F0}ms，心跳 {HeartbeatInterval.TotalSeconds:F0}s；"
            + $"初始待播 {backlog} 段/{pendingAudio.TotalMilliseconds:F0}ms。");
    }

    public void Start()
    {
        if (_task is not null || _disposed)
        {
            return;
        }

        _task = Task.Run(() => RunAsync(_stop.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                Observe();
            }
        }
        catch (OperationCanceledException)
        {
            // 停止路径：由 DisposeAsync 做最后一次补齐观测。
        }
        catch (Exception ex)
        {
            // 观测线程绝不能影响会话本身。
            RuntimeLog.Error(LogArea.Pipeline, $"[{_sessionId}] 日志观测线程异常，已停止观测（会话继续）。", ex);
        }
    }

    private void Observe()
    {
        var now = _clock();
        ObserveSegments();
        ObserveChannel();
        ObservePlayback();
        ObserveCapture(now);
    }

    /// <summary>段首次出现、状态迁移与终态（含各阶段耗时与失败原因）。</summary>
    private void ObserveSegments()
    {
        foreach (var segment in _scheduler.Segments)
        {
            // 段的「切出并提交」由分发线程在提交时记录；这里只补后续状态迁移与终态。
            if (_states.TryGetValue(segment.Id, out var previous) && previous != segment.State)
            {
                RuntimeLog.Info(LogArea.Pipeline, $"段 {segment.Id} 状态 {previous} → {segment.State}。");
            }

            _states[segment.Id] = segment.State;

            if (Segment.IsTerminal(segment.State) && _finished.Add(segment.Id))
            {
                LogTerminal(segment);
            }
        }
    }

    private void LogTerminal(Segment segment)
    {
        var builder = new StringBuilder(320);
        builder.Append($"段 {segment.Id} 终态 {segment.State}：Pcm {Seconds(segment.PcmStart)}～{Seconds(segment.PcmEnd)}s");
        builder.Append($"; ASR={StageDuration(segment.RecognitionStartedAt, segment.RecognitionCompletedAt, segment)}");
        builder.Append($"; 翻译={StageDuration(segment.TranslationStartedAt, segment.TranslationCompletedAt, segment)}");
        builder.Append($"; TTS首帧={StageDuration(segment.SynthesisStartedAt, segment.SynthesisFirstFrameAt, segment)}");
        builder.Append($"; TTS总={TotalSynthesisDuration(segment)}");
        builder.Append(segment.Latency is { } latency ? $"; SL={Milliseconds(latency)}" : "; SL=无（未送入设备或不播报）");

        if (segment.SourceText is { } source)
        {
            builder.Append($"; 原文「{SingleLine(source, 60)}」");
        }

        if (segment.TranslatedText is { } translated)
        {
            builder.Append($"; 译文「{SingleLine(translated, 60)}」");
        }

        if (segment.DropReason is { } reason)
        {
            builder.Append($"; 丢弃原因 {reason}");
        }

        if (!string.IsNullOrWhiteSpace(segment.DropDetail))
        {
            builder.Append($"; 说明 {SingleLine(segment.DropDetail, 220)}");
        }

        var level = segment.DropReason switch
        {
            null => LogLevel.Info,
            SegmentDropReason.RecognitionFailed or SegmentDropReason.TranslationFailed
                or SegmentDropReason.SynthesisFailed => LogLevel.Error,
            SegmentDropReason.PlaybackBacklog or SegmentDropReason.ChannelBacklog
                or SegmentDropReason.StagePaused => LogLevel.Warn,
            _ => LogLevel.Info,
        };

        RuntimeLog.Write(level, LogArea.Pipeline, builder.ToString());
    }

    /// <summary>段通道满挤掉最旧段：这是「内容消失」的直接原因，必须留痕。</summary>
    private void ObserveChannel()
    {
        var evicted = _feed.EvictedSegments;
        if (evicted <= _lastEvicted)
        {
            return;
        }

        var delta = evicted - _lastEvicted;
        _lastEvicted = evicted;
        var recent = _feed.RecentEvicted;
        var details = recent.Count == 0
            ? string.Empty
            : "；最近挤出：" + string.Join(
                "，",
                recent.Select(segment =>
                    $"{segment.Id}（Pcm {Seconds(segment.PcmStart)}～{Seconds(segment.PcmEnd)}s，{segment.DropReason}）"));

        RuntimeLog.Warn(
            LogArea.Segmentation,
            $"段通道积压：新挤出 {delta} 段（累计 {evicted}，通道容量 {_feed.ChannelCapacity}，当前残留 {_feed.ChannelPending}），"
            + $"这些段不进入识别{details}。");
    }

    /// <summary>待播积压与丢弃：队列深度超阈值时提示一次，回落后再提示恢复。</summary>
    private void ObservePlayback()
    {
        var backlogDrops = _scheduler.BacklogDrops;
        if (backlogDrops > _lastBacklogDrops)
        {
            var delta = backlogDrops - _lastBacklogDrops;
            _lastBacklogDrops = backlogDrops;
            var victims = _scheduler.Segments
                .Where(segment => segment.DropReason == SegmentDropReason.PlaybackBacklog)
                .TakeLast(5)
                .Select(segment => segment.Id);
            RuntimeLog.Warn(
                LogArea.Playback,
                $"待播积压丢弃 +{delta} 段（累计 {backlogDrops}）：当前待播 {_queue.PendingSegments} 段/"
                + $"{_queue.PendingAudio.TotalMilliseconds:F0}ms，已写入设备 {_framesWritten()} 帧；"
                + $"最近被丢段：{string.Join("，", victims)}。");
        }

        var stagePaused = _scheduler.StagePausedDrops;
        if (stagePaused > _lastStagePausedDrops)
        {
            RuntimeLog.Warn(
                LogArea.Pipeline,
                $"阶段熔断暂停导致丢弃 +{stagePaused - _lastStagePausedDrops} 段（累计 {stagePaused}）："
                + $"连续失败触发暂停，期间新段不处理；熔断触发 {_scheduler.CircuitBreakerTrips} 次。");
            _lastStagePausedDrops = stagePaused;
        }

        var pendingAudio = _queue.PendingAudio;
        var backlogged = _queue.PendingSegments >= 2 || pendingAudio >= BacklogWarnAudio;
        if (backlogged && !_backlogWarningActive)
        {
            _backlogWarningActive = true;
            RuntimeLog.Info(
                LogArea.Playback,
                $"待播积压上升：{_queue.PendingSegments} 段/{pendingAudio.TotalMilliseconds:F0}ms"
                + $"（上限见 audio.output.backlogMaxAudioMs / backlogMaxSegments）。");
        }
        else if (!backlogged && _backlogWarningActive)
        {
            _backlogWarningActive = false;
            RuntimeLog.Info(LogArea.Playback, "待播积压已回落。");
        }
    }

    /// <summary>采集心跳：回调、字节、连续静音、VAD 计数；同时把播放与管线计数合成一行，便于还原会话状态。</summary>
    private void ObserveCapture(TimeSpan now)
    {
        var capture = _capture();
        if (capture is not null)
        {
            var callbacks = capture.CallbackCount;
            if (!_firstCallbackLogged && callbacks > 0)
            {
                _firstCallbackLogged = true;
                RuntimeLog.Info(
                    LogArea.Capture,
                    $"采集已收到首个回调：设备 {capture.DeviceName}；回调 {callbacks}，设备字节 {capture.DeviceBytes}。");
            }
        }

        if (now - _lastHeartbeatAt < HeartbeatInterval)
        {
            return;
        }

        _lastHeartbeatAt = now;

        var frames = _framesWritten();
        var underruns = _queue.Underruns;
        var callbacksTotal = capture?.CallbackCount ?? 0;
        var deviceBytes = capture?.DeviceBytes ?? 0;
        var droppedBytes = capture?.Buffer.DroppedBytes ?? 0;
        var recoveries = _captureRecoveries();
        var silentFor = capture?.SilentFor ?? TimeSpan.Zero;
        var vad = _feed.VadStats;

        RuntimeLog.Info(
            LogArea.Capture,
            $"心跳 {Seconds(now)}s：采集回调 {callbacksTotal}（+{callbacksTotal - _lastCallbacks}），"
            + $"设备字节 {deviceBytes}（+{deviceBytes - _lastDeviceBytes}），环形缓冲丢弃 {droppedBytes} 字节（+{droppedBytes - _lastDroppedBytes}），"
            + $"连续静音 {silentFor.TotalSeconds:F1}s，设备 {capture?.DeviceName ?? "（未建立）"}"
            + (recoveries > 0 ? $"，设备重建 {recoveries} 次（+{recoveries - _lastRecoveries}）" : string.Empty)
            + $"；VAD 帧 {vad.FramesProcessed}，产出 {vad.EmittedSegments} 段，过短 {vad.ShortSegmentDrops}，强制切分 {vad.ForcedCuts}，"
            + $"静音门限 {vad.SilenceGateEpisodes} 次/{vad.SilenceGateDuration.TotalSeconds:F1}s"
            + $"；播放写入 {frames} 帧（+{frames - _lastFrames}），欠载 {underruns}（+{underruns - _lastUnderruns}），"
            + $"待播 {_queue.PendingSegments} 段/{_queue.PendingAudio.TotalMilliseconds:F0}ms，"
            + $"播放设备重建 {_player()?.ReopenCount ?? 0} 次"
            + $"；提交 {_scheduler.Segments.Count} 段，在飞 {_scheduler.PendingCount}，"
            + $"积压丢弃 {_scheduler.BacklogDrops}，阶段暂停丢弃 {_scheduler.StagePausedDrops}，回声过滤 {_scheduler.EchoSuppressedCount}。");

        _lastCallbacks = callbacksTotal;
        _lastDeviceBytes = deviceBytes;
        _lastDroppedBytes = droppedBytes;
        _lastFrames = frames;
        _lastUnderruns = underruns;
        _lastRecoveries = recoveries;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();

        if (_task is not null)
        {
            try
            {
                await _task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }
        }

        try
        {
            // 最后一次补齐：停止宽限期跑完的段在这里落终态行，之后调度器才被释放。
            Observe();
        }
        catch (Exception ex)
        {
            RuntimeLog.Error(LogArea.Pipeline, $"[{_sessionId}] 停止时补齐段状态失败（不影响停止）。", ex);
        }

        _stop.Dispose();
    }

    private static string StageDuration(TimeSpan? started, TimeSpan? completed, Segment segment)
    {
        if (started is null)
        {
            return "未进入";
        }

        var ended = completed ?? (Segment.IsTerminal(segment.State) ? segment.EndedAt : null);
        return ended is { } end ? Milliseconds(end - started.Value) : "进行中";
    }

    /// <summary>合成总耗时：从进入 Synthesizing 到段终态（含播放与失败收尾）。</summary>
    private static string TotalSynthesisDuration(Segment segment)
    {
        if (segment.SynthesisStartedAt is not { } started)
        {
            return "未进入";
        }

        return segment.EndedAt is { } ended ? Milliseconds(ended - started) : "进行中";
    }

    private static string Milliseconds(TimeSpan value) => $"{value.TotalMilliseconds:F0}ms";

    private static string Seconds(TimeSpan value) => value.TotalSeconds.ToString("F2");

    /// <summary>日志保持一行：换行压成空格，过长截断（完整内容仍在会话记录里）。</summary>
    private static string SingleLine(string value, int max)
    {
        var single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }
}
