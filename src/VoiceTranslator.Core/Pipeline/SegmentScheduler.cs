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
/// 两个通知分别对应 SL 终点（首帧送入输出设备）与段的 Completed（docs/音频链路设计.md §5）。
/// </summary>
public sealed class SegmentScheduler : IAsyncDisposable
{
    /// <summary>翻译并发上限（docs/翻译流水线设计.md §2.2）。</summary>
    public const int DefaultTranslationConcurrency = 2;

    private readonly RecognitionStage _recognition;
    private readonly TranslationStage _translation;
    private readonly SynthesisStage[] _synthesisStages;
    private readonly PlaybackQueue _playback;
    private readonly Func<TimeSpan> _clock;

    private readonly SemaphoreSlim _recognitionGate = new(1, 1);
    private readonly SemaphoreSlim _translationGate = new(DefaultTranslationConcurrency, DefaultTranslationConcurrency);
    private readonly SemaphoreSlim _synthesisGate;
    private readonly ConcurrentQueue<int> _freeSynthesizers = new();

    private readonly object _sync = new();
    private readonly LinkedList<Feed> _order = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly List<Segment> _segments = new();
    private readonly List<string> _backlogVictims = new();
    private readonly CancellationTokenSource _shutdown = new();

    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _outstanding;
    private long _backlogDrops;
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
    public SegmentScheduler(
        ISpeechRecognizer recognizer,
        ITranslator translator,
        IReadOnlyList<ISpeechSynthesizer> synthesizers,
        PlaybackQueue playbackQueue,
        SegmentTimeouts? timeouts = null,
        Func<TimeSpan>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(synthesizers);
        ArgumentNullException.ThrowIfNull(playbackQueue);

        if (synthesizers.Count == 0)
        {
            throw new ArgumentException("至少需要一个合成客户端（D-16：同一客户端不允许并行合成）。", nameof(synthesizers));
        }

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
        _recognition = new RecognitionStage(recognizer, resolvedTimeouts, _clock);
        _translation = new TranslationStage(translator, resolvedTimeouts, _clock);
        _synthesisStages = synthesizers.Select(client => new SynthesisStage(client, resolvedTimeouts, _clock)).ToArray();
        _synthesisGate = new SemaphoreSlim(_synthesisStages.Length, _synthesisStages.Length);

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

    /// <summary>观测到的翻译最大并发（验证并发上限用）。</summary>
    public int MaxTranslationConcurrency => Volatile.Read(ref _maxTranslationActive);

    /// <summary>观测到的合成最大并发（等于合成客户端池大小）。</summary>
    public int MaxSynthesisConcurrency => Volatile.Read(ref _maxSynthesisActive);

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
            if (_feeds.ContainsKey(segment.Id))
            {
                throw new ArgumentException($"段 {segment.Id} 已提交。", nameof(segment));
            }

            if (_shutdown.IsCancellationRequested)
            {
                throw new InvalidOperationException("调度器已停止，不能再提交段（FR-501）。");
            }

            feed = new Feed(segment, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
            _feeds.Add(segment.Id, feed);
            _segments.Add(segment);
            _order.AddLast(feed);

            if (_outstanding++ == 0)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            feed.Task = Task.Run(() => RunAsync(feed, pcm.ToArray()));
        }

        return segment;
    }

    /// <summary>播放侧取到某段第一个数据帧时调用：记录 SL 终点（首帧送入输出设备）。</summary>
    public bool NotifySegmentPlaying(string segmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        lock (_sync)
        {
            if (!_feeds.TryGetValue(segmentId, out var feed) || feed.Segment.State != SegmentState.Synthesizing)
            {
                return false;
            }

            feed.Segment.Advance(SegmentState.Playing, _clock());
            return true;
        }
    }

    /// <summary>播放侧写完某段最后一帧后调用：段进入 Completed 并记录结束时刻。</summary>
    public bool NotifySegmentPlayed(string segmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        lock (_sync)
        {
            if (!_feeds.TryGetValue(segmentId, out var feed) || feed.Segment.State != SegmentState.Playing)
            {
                return false;
            }

            feed.Segment.Advance(SegmentState.Completed, _clock());
            SettleLocked(feed);
            return true;
        }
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

            var translatedText = await TranslateAsync(segment, sourceText, token);
            if (segment.State == SegmentState.Dropped)
            {
                return;
            }

            segment.Advance(SegmentState.Translated, _clock());
            segment.SetTranslatedText(translatedText);

            await SynthesizeAsync(feed, translatedText, token);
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

    private async Task<string> RecognizeAsync(Feed feed, byte[] pcm, CancellationToken token)
    {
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

        public Task? Task { get; set; }
    }
}
