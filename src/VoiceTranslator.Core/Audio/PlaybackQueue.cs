namespace VoiceTranslator.Core.Audio;

/// <summary>一次取帧的结果：归属于哪一段、是否为该段首帧/末帧、是否为欠载补的静音帧。</summary>
/// <param name="SegmentId">该帧所属的段 id；队列为空时无意义。</param>
/// <param name="IsSegmentFirst">该段第一个真正送入输出设备的音频帧，播放侧据此打 SL 终点并登记回声抑制的播放起点。</param>
/// <param name="IsSegmentEnd">该段音频已播完，播放侧据此把段推进到 Completed 并登记播放终点。</param>
/// <param name="IsUnderrun">为 true 时返回的是静音帧（FR-405）：可播数据不足一帧，调用方不应据此打播报打点。</param>
public readonly record struct PlaybackFrame(string SegmentId, bool IsSegmentFirst, bool IsSegmentEnd, bool IsUnderrun);

/// <summary>
/// 段级播放队列（docs/音频链路设计.md §5、docs/翻译流水线设计.md §4.1）：
/// 按段序 FIFO 供播放侧按 20ms 帧取用；待播累计音频或段数超限时丢弃最旧的**未开播**段（FR-404），
/// 可取数据不足一帧时写静音帧并计 <see cref="Underruns"/>（FR-405）。
/// 纯内存结构、只依赖统一格式 PCM，可在无音频设备的环境下测试（NFR-09）；
/// 线程安全：合成侧 <see cref="Append"/> 与播放侧 <see cref="TryReadFrame"/> 可来自不同线程。
/// </summary>
public sealed class PlaybackQueue
{
    /// <summary>默认帧长：20ms = 320 样本 = 640 字节（docs/音频链路设计.md §2）。</summary>
    public const int DefaultFrameBytes = 640;

    /// <summary>被丢弃的段 id 只用于忽略其后续入队，保留最近若干个即可。</summary>
    private const int RecentlyDroppedCapacity = 16;

    private readonly object _sync = new();
    private readonly LinkedList<Entry> _entries = new();
    private readonly Queue<string> _recentlyDropped = new();
    private readonly int _frameBytes;
    private readonly long _maxAudioBytes;
    private readonly int _maxPendingSegments;

    private long _pendingBytes;
    private long _underruns;

    /// <param name="maxPendingAudioMs">待播累计音频上限（默认 5000ms，FR-404）。</param>
    /// <param name="maxPendingSegments">待播段数上限（默认 3，FR-404）。</param>
    /// <param name="frameBytes">播放帧长，默认 20ms。</param>
    public PlaybackQueue(
        int maxPendingAudioMs = 5000,
        int maxPendingSegments = 3,
        int frameBytes = DefaultFrameBytes)
    {
        if (maxPendingAudioMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingAudioMs), maxPendingAudioMs, "待播音频上限必须大于 0。");
        }

        if (maxPendingSegments <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingSegments), maxPendingSegments, "待播段数上限必须大于 0。");
        }

        if (frameBytes <= 0 || frameBytes % (PcmFormat.Speech16kMono.BitsPerSample / 8) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameBytes), frameBytes, "帧长必须是正整数且按 16bit 样本对齐。");
        }

        _frameBytes = frameBytes;
        _maxAudioBytes = PcmFormat.Speech16kMono.BytesPerSecond * (long)maxPendingAudioMs / 1000;
        _maxPendingSegments = maxPendingSegments;
    }

    public int FrameBytes => _frameBytes;

    /// <summary>队列中的段数（含正在播的段）。</summary>
    public int PendingSegments
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>队列中尚未播出的音频时长。</summary>
    public TimeSpan PendingAudio
    {
        get
        {
            lock (_sync)
            {
                return TimeSpan.FromSeconds(_pendingBytes / (double)PcmFormat.Speech16kMono.BytesPerSecond);
            }
        }
    }

    /// <summary>欠载补静音的次数（FR-405），供日志与界面提示使用。</summary>
    public long Underruns => Interlocked.Read(ref _underruns);

    public bool IsEmpty
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count == 0;
            }
        }
    }

    /// <summary>
    /// 追加某段的音频。返回本次因积压被丢弃的段 id（由旧到新），调用方据此把段标为
    /// <see cref="Pipeline.SegmentDropReason.PlaybackBacklog"/> 并取消其未完成的合成（FR-404）。
    /// 已丢弃段的后续入队直接忽略，避免取消竞态把音频又塞回队列。
    /// </summary>
    public IReadOnlyList<string> Append(string segmentId, ReadOnlyMemory<byte> pcm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        if (pcm.IsEmpty)
        {
            return Array.Empty<string>();
        }

        lock (_sync)
        {
            if (_recentlyDropped.Contains(segmentId))
            {
                return Array.Empty<string>();
            }

            var entry = Find(segmentId);
            if (entry is null)
            {
                entry = new Entry(segmentId);
                _entries.AddLast(entry);
            }

            entry.Chunks.Add(pcm.ToArray());
            entry.RemainingBytes += pcm.Length;
            _pendingBytes += pcm.Length;

            return TrimBacklogLocked(segmentId);
        }
    }

    /// <summary>标记该段音频已全部到达：取到末帧后队列自动移除该段。</summary>
    public void Complete(string segmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        lock (_sync)
        {
            var entry = Find(segmentId);
            if (entry is not null)
            {
                entry.Completed = true;
            }
        }
    }

    /// <summary>
    /// 取一帧（<see cref="FrameBytes"/> 字节）。队列为空返回 false 且不写目标缓冲；
    /// 可播数据不足一帧时写入静音并计一次欠载（FR-405），不再等待；段尾不足一帧则补静音收尾，不算欠载。
    /// </summary>
    public bool TryReadFrame(Span<byte> destination, out PlaybackFrame frame)
    {
        if (destination.Length < _frameBytes)
        {
            throw new ArgumentException($"目标缓冲至少需要 {_frameBytes} 字节。", nameof(destination));
        }

        lock (_sync)
        {
            if (_entries.First is not { } node)
            {
                frame = default;
                return false;
            }

            var entry = node.Value;
            if (entry.RemainingBytes >= _frameBytes)
            {
                var isFirst = !entry.Started;
                entry.Started = true;
                CopyLocked(entry, destination[.._frameBytes]);
                entry.RemainingBytes -= _frameBytes;
                _pendingBytes -= _frameBytes;

                var isEnd = entry.Completed && entry.RemainingBytes == 0;
                if (isEnd)
                {
                    RemoveLocked(node);
                }

                frame = new PlaybackFrame(entry.Id, isFirst, isEnd, false);
                return true;
            }

            if (entry.Completed)
            {
                // 段尾不足一帧（含「音频已被取完、结束标记后到」）：补静音凑满再播，避免半帧写入造成的爆音；
                // 该段已完整结束，不算欠载。这一帧同时是播放侧可靠拿到「段播完」事件的唯一位置。
                var isFirst = !entry.Started;
                entry.Started = true;
                var copied = CopyLocked(entry, destination[..entry.RemainingBytes]);
                destination[copied.._frameBytes].Clear();
                _pendingBytes -= entry.RemainingBytes;
                entry.RemainingBytes = 0;
                RemoveLocked(node);
                frame = new PlaybackFrame(entry.Id, isFirst, true, false);
                return true;
            }

            destination[.._frameBytes].Clear();
            _underruns++;
            frame = new PlaybackFrame(entry.Id, false, false, true);
            return true;
        }
    }

    /// <summary>清空队列（会话停止），返回被清掉的段 id，由调用方补记丢弃。</summary>
    public IReadOnlyList<string> Clear()
    {
        lock (_sync)
        {
            var ids = _entries.Select(entry => entry.Id).ToArray();
            _entries.Clear();
            _pendingBytes = 0;
            return ids;
        }
    }

    private Entry? Find(string segmentId)
    {
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.Id, segmentId, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// 积压裁剪：累计音频或段数超限时，从旧到新丢弃「未开播」的段；正在播的段不打断，
    /// 刚追加音频的段不丢（单段音频本来就可能长于上限，丢它等于永远播不出声）。
    /// </summary>
    private IReadOnlyList<string> TrimBacklogLocked(string newestId)
    {
        List<string>? dropped = null;

        while (_pendingBytes > _maxAudioBytes || _entries.Count > _maxPendingSegments)
        {
            var victim = FindDroppableLocked(newestId);
            if (victim is null)
            {
                break;
            }

            dropped ??= new List<string>();
            dropped.Add(victim.Value.Id);
            RemoveLocked(victim);
            RememberDroppedLocked(victim.Value.Id);
        }

        return (IReadOnlyList<string>?)dropped ?? Array.Empty<string>();
    }

    private LinkedListNode<Entry>? FindDroppableLocked(string newestId)
    {
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            if (node.Value.Started || string.Equals(node.Value.Id, newestId, StringComparison.Ordinal))
            {
                continue;
            }

            return node;
        }

        return null;
    }

    private void RememberDroppedLocked(string segmentId)
    {
        _recentlyDropped.Enqueue(segmentId);
        while (_recentlyDropped.Count > RecentlyDroppedCapacity)
        {
            _recentlyDropped.Dequeue();
        }
    }

    private void RemoveLocked(LinkedListNode<Entry> node)
    {
        _pendingBytes -= node.Value.RemainingBytes;
        node.Value.RemainingBytes = 0;
        _entries.Remove(node);
    }

    private static int CopyLocked(Entry entry, Span<byte> destination)
    {
        var copied = 0;
        while (copied < destination.Length && entry.ChunkIndex < entry.Chunks.Count)
        {
            var chunk = entry.Chunks[entry.ChunkIndex];
            var available = chunk.Length - entry.ChunkOffset;
            var take = Math.Min(available, destination.Length - copied);
            chunk.AsSpan(entry.ChunkOffset, take).CopyTo(destination[copied..]);

            copied += take;
            entry.ChunkOffset += take;
            if (entry.ChunkOffset == chunk.Length)
            {
                entry.ChunkIndex++;
                entry.ChunkOffset = 0;
            }
        }

        return copied;
    }

    private sealed class Entry
    {
        public Entry(string id) => Id = id;

        public string Id { get; }

        public List<byte[]> Chunks { get; } = new();

        public int ChunkIndex { get; set; }

        public int ChunkOffset { get; set; }

        public int RemainingBytes { get; set; }

        /// <summary>合成侧已声明该段音频全部到达。</summary>
        public bool Completed { get; set; }

        /// <summary>播放侧已取出过该段的音频帧；一旦开播就不再作为积压丢弃对象（FR-404）。</summary>
        public bool Started { get; set; }
    }
}
