using System.Buffers.Binary;

namespace VoiceTranslator.Core.Audio;

/// <summary>VAD 切出的一段语音：段音频（16kHz / 单声道 / 16bit）与其在采集流中的起止偏移。</summary>
/// <param name="PcmStart">段音频起点（含预卷）。</param>
/// <param name="PcmEnd">语音结束时刻，不含断句门限的静音尾巴，是 SL 的起算点（需求 §2）。</param>
/// <param name="Audio">段音频，含预卷与最多 <see cref="VadOptions.TailSilence"/> 的段尾静音。</param>
/// <param name="WasForcedCut">是否因超过最长段被强制切分（FR-203），日志据此标记。</param>
public sealed record SpeechSegment(TimeSpan PcmStart, TimeSpan PcmEnd, byte[] Audio, bool WasForcedCut);

/// <summary>切句阶段的会话级计数；这几类事件不产生段，不进入段状态机（docs/翻译流水线设计.md §1.3）。</summary>
public sealed record VoiceActivityStats(
    long FramesProcessed,
    long EmittedSegments,
    long ShortSegmentDrops,
    long ForcedCuts,
    long SilenceGateEpisodes,
    TimeSpan SilenceGateDuration);

/// <summary>
/// 本地 VAD 切句状态机（docs/音频链路设计.md §4）：按 20ms 帧计算能量，连续 3 帧语音起段，
/// 连续静音达到断句门限结束段，超过最长段强制切分，短于最短有效时长的段丢弃；
/// 同时按 FR-207 维护静音门限状态与计数。
/// 只依赖统一格式 PCM 与单调时间，可在无音频设备的环境下单元测试（NFR-09）。
/// </summary>
public sealed class VoiceActivitySegmenter
{
    private const int FrameMilliseconds = 20;
    private static readonly int BytesPerMillisecond = PcmFormat.Speech16kMono.BytesPerSecond / 1000;
    private static readonly int FrameBytes = FrameMilliseconds * BytesPerMillisecond;
    private const int StartRunFrames = 3;

    private readonly VadOptions _options;
    private readonly TimeSpan _origin;
    private readonly int _endSilenceBytes;
    private readonly int _firstEndSilenceBytes;
    private readonly int _maxBytes;
    private readonly int _minSpeechBytes;
    private readonly int _tailBytes;
    private readonly int _gateHoldBytes;
    private readonly int _gateResumeBytes;

    private readonly byte[] _frame = new byte[FrameBytes];
    private int _frameFill;

    private readonly byte[] _pending = new byte[StartRunFrames * FrameBytes];
    private int _pendingBytes;
    private int _speechRunFrames;

    private readonly byte[] _preRoll;
    private int _preRollWrite;
    private int _preRollCount;

    private readonly byte[] _segment;
    private int _segmentBytes;
    private long _segmentStartOffset;
    private long _lastSpeechEndOffset;
    private long _lastSilenceStart;
    private long _speechBytes;
    private long _trailingSilenceBytes;
    private bool _inSpeech;

    private readonly Queue<SpeechSegment> _ready = new();

    private long _totalBytes;
    private long _framesProcessed;
    private long _emittedSegments;
    private long _shortSegmentDrops;
    private long _forcedCuts;

    private bool _gateActive;
    private long _gateQuietBytes;
    private long _gateLoudBytes;
    private long _gateBytes;
    private long _gateEpisodes;

    /// <param name="options">切句参数，默认 <see cref="VadOptions.Default"/>。</param>
    /// <param name="timelineOrigin">采集流起点对应的会话时刻，默认从 0 起算。</param>
    public VoiceActivitySegmenter(VadOptions? options = null, TimeSpan? timelineOrigin = null)
    {
        _options = options ?? VadOptions.Default;
        _origin = timelineOrigin ?? TimeSpan.Zero;
        Validate(_options);

        _endSilenceBytes = ToFrameBytes(_options.EndSilence);
        _firstEndSilenceBytes = ToFrameBytes(_options.FirstSegmentEndSilence);
        _maxBytes = ToFrameBytes(_options.MaxSegment);
        _minSpeechBytes = ToFrameBytes(_options.MinSpeech);
        _tailBytes = ToFrameBytes(_options.TailSilence);
        _gateHoldBytes = ToFrameBytes(_options.SilenceGateHold);
        _gateResumeBytes = ToFrameBytes(_options.SilenceGateResume);

        _preRoll = new byte[ToFrameBytes(_options.PreRoll)];
        _segment = new byte[_maxBytes + _tailBytes + _preRoll.Length + _pending.Length];
    }

    /// <summary>是否处于静音态（FR-207）：当前输入持续低于静音门限且已超过保持时长。</summary>
    public bool SilenceGateActive => _gateActive;

    /// <summary>切句阶段的会话级计数快照。</summary>
    public VoiceActivityStats Stats => new(
        _framesProcessed,
        _emittedSegments,
        _shortSegmentDrops,
        _forcedCuts,
        _gateEpisodes,
        TimeSpan.FromMilliseconds(_gateBytes / (double)BytesPerMillisecond));

    public int PendingSegments => _ready.Count;

    /// <summary>送入统一格式 PCM（长度任意，内部按 20ms 帧组装），产出的段用 <see cref="TryTakeSegment"/> 取走。</summary>
    public void Push(ReadOnlySpan<byte> pcm)
    {
        while (!pcm.IsEmpty)
        {
            var take = Math.Min(FrameBytes - _frameFill, pcm.Length);
            pcm[..take].CopyTo(_frame.AsSpan(_frameFill));
            _frameFill += take;
            pcm = pcm[take..];

            if (_frameFill == FrameBytes)
            {
                ProcessFrame(_frame);
                _frameFill = 0;
            }
        }
    }

    /// <summary>取出一段已完成切分的语音；没有时返回 false。</summary>
    public bool TryTakeSegment(out SpeechSegment segment)
    {
        if (_ready.Count > 0)
        {
            segment = _ready.Dequeue();
            return true;
        }

        segment = null!;
        return false;
    }

    /// <summary>
    /// 流结束时收尾：把仍在进行中的段按当前内容产出（短于最短有效时长则丢弃）。
    /// 返回收尾前开口段的语音时长（不含段尾静音；没有开口段为 0），调用方据此判断「停止时最后一句有多长」
    /// 以及它是否短到不足成段（Q-14：停止语义）。
    /// </summary>
    public TimeSpan Flush()
    {
        var openSegment = _inSpeech ? ToTime(_speechBytes) : TimeSpan.Zero;

        if (_inSpeech)
        {
            EmitSegment(_segmentBytes, forced: false);
        }

        ResetToSilence();
        return openSegment;
    }

    private void ProcessFrame(ReadOnlySpan<byte> frame)
    {
        var frameStart = _totalBytes;
        var frameEnd = frameStart + frame.Length;
        _totalBytes = frameEnd;
        _framesProcessed++;

        var dbfs = EnergyDbfs(frame);
        UpdateSilenceGate(dbfs, frame.Length);
        var isSpeech = dbfs >= _options.SpeechThresholdDbfs;

        if (!_inSpeech)
        {
            TrackSilenceOrStart(frame, isSpeech, frameStart, frameEnd);
            return;
        }

        if (isSpeech)
        {
            AppendSegment(frame);
            _speechBytes += frame.Length;
            _lastSpeechEndOffset = frameEnd;
            _trailingSilenceBytes = 0;
            _lastSilenceStart = _segmentBytes;
        }
        else
        {
            if (_trailingSilenceBytes == 0)
            {
                _lastSilenceStart = _segmentBytes;
            }

            if (_trailingSilenceBytes + frame.Length <= _tailBytes)
            {
                AppendSegment(frame);
            }

            _trailingSilenceBytes += frame.Length;
            var threshold = _emittedSegments == 0 ? _firstEndSilenceBytes : _endSilenceBytes;
            if (_trailingSilenceBytes >= threshold)
            {
                EmitSegment(_segmentBytes, forced: false);
                ResetToSilence();
                return;
            }
        }

        if (_segmentBytes >= _maxBytes)
        {
            // 最长段强制切分：优先切在最近 1s 内的静音起点，避免把字切在中间。
            var cut = _segmentBytes;
            if (_lastSilenceStart > 0 && _segmentBytes - _lastSilenceStart <= PcmFormat.Speech16kMono.BytesPerSecond)
            {
                cut = (int)_lastSilenceStart;
            }

            EmitSegment(cut, forced: true);
            ResetToSilence();
        }
    }

    private void TrackSilenceOrStart(ReadOnlySpan<byte> frame, bool isSpeech, long frameStart, long frameEnd)
    {
        if (!isSpeech)
        {
            _speechRunFrames = 0;
            _pendingBytes = 0;
            AppendPreRoll(frame);
            return;
        }

        frame.CopyTo(_pending.AsSpan(_pendingBytes));
        _pendingBytes += frame.Length;
        _speechRunFrames++;

        if (_speechRunFrames < StartRunFrames)
        {
            return;
        }

        // 起段：预卷 + 连续 3 帧语音（含当前帧）。pcmStart 取预卷起点。
        var pendingSpeechStart = frameStart - (_pendingBytes - frame.Length);
        _segmentBytes = 0;
        _segmentStartOffset = Math.Max(0, pendingSpeechStart - _preRollCount);

        CopyPreRollToSegment();
        _pending.AsSpan(0, _pendingBytes).CopyTo(_segment.AsSpan(_segmentBytes));
        _segmentBytes += _pendingBytes;

        _lastSpeechEndOffset = frameEnd;
        _speechBytes = _pendingBytes;
        _trailingSilenceBytes = 0;
        _lastSilenceStart = _segmentBytes;
        _inSpeech = true;
        _pendingBytes = 0;
        _speechRunFrames = 0;
        _preRollCount = 0;
        _preRollWrite = 0;
    }

    private void AppendSegment(ReadOnlySpan<byte> frame)
    {
        if (_segmentBytes + frame.Length > _segment.Length)
        {
            // 参数组合异常时不做静默截断以外的兜底：只保留能放下的部分，由强制切分收尾。
            frame = frame[..Math.Max(0, _segment.Length - _segmentBytes)];
        }

        frame.CopyTo(_segment.AsSpan(_segmentBytes));
        _segmentBytes += frame.Length;
    }

    private void AppendPreRoll(ReadOnlySpan<byte> frame)
    {
        var capacity = _preRoll.Length;
        if (capacity == 0)
        {
            return;
        }

        var offset = 0;
        while (offset < frame.Length)
        {
            var chunk = Math.Min(frame.Length - offset, capacity - _preRollWrite);
            frame.Slice(offset, chunk).CopyTo(_preRoll.AsSpan(_preRollWrite));
            _preRollWrite = (_preRollWrite + chunk) % capacity;
            offset += chunk;
        }

        _preRollCount = Math.Min(capacity, _preRollCount + frame.Length);
    }

    private void CopyPreRollToSegment()
    {
        if (_preRollCount == 0)
        {
            return;
        }

        var capacity = _preRoll.Length;
        var start = (_preRollWrite - _preRollCount + capacity) % capacity;
        var remaining = _preRollCount;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, capacity - start);
            _preRoll.AsSpan(start, chunk).CopyTo(_segment.AsSpan(_segmentBytes));
            _segmentBytes += chunk;
            remaining -= chunk;
            start = (start + chunk) % capacity;
        }
    }

    private void EmitSegment(int length, bool forced)
    {
        if (_speechBytes < _minSpeechBytes)
        {
            _shortSegmentDrops++;
            return;
        }

        var audio = new byte[length];
        Array.Copy(_segment, audio, length);
        _ready.Enqueue(new SpeechSegment(
            _origin + ToTime(_segmentStartOffset),
            _origin + ToTime(_lastSpeechEndOffset),
            audio,
            forced));
        _emittedSegments++;
        if (forced)
        {
            _forcedCuts++;
        }
    }

    private void ResetToSilence()
    {
        _inSpeech = false;
        _segmentBytes = 0;
        _speechBytes = 0;
        _trailingSilenceBytes = 0;
        _lastSilenceStart = 0;
        _pendingBytes = 0;
        _speechRunFrames = 0;
        _preRollCount = 0;
        _preRollWrite = 0;
    }

    private void UpdateSilenceGate(double dbfs, int frameBytes)
    {
        if (dbfs < _options.SilenceGateDbfs)
        {
            _gateQuietBytes += frameBytes;
            _gateLoudBytes = 0;
            if (!_gateActive && _gateQuietBytes >= _gateHoldBytes)
            {
                _gateActive = true;
                _gateEpisodes++;
            }
        }
        else
        {
            _gateQuietBytes = 0;
            if (_gateActive)
            {
                _gateLoudBytes += frameBytes;
                if (_gateLoudBytes >= _gateResumeBytes)
                {
                    _gateActive = false;
                    _gateLoudBytes = 0;
                }
            }
        }

        if (_gateActive)
        {
            _gateBytes += frameBytes;
        }
    }

    /// <summary>帧能量：20 × log10(RMS / 32768)；全零帧返回 -100（不返回 -∞，避免计数算术出现非数）。</summary>
    private static double EnergyDbfs(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 2)
        {
            return -100;
        }

        var sum = 0.0;
        var count = 0;
        for (var offset = 0; offset + 2 <= frame.Length; offset += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(frame[offset..]) / 32768.0;
            sum += sample * sample;
            count++;
        }

        var rms = Math.Sqrt(sum / count);
        return rms <= 0 ? -100 : 20 * Math.Log10(rms);
    }

    private TimeSpan ToTime(long byteOffset) => TimeSpan.FromMilliseconds(byteOffset / (double)BytesPerMillisecond);

    private static int ToFrameBytes(TimeSpan duration)
    {
        var frames = (int)Math.Round(duration.TotalMilliseconds / FrameMilliseconds);
        return frames * FrameBytes;
    }

    private static void Validate(VadOptions options)
    {
        if (options.SpeechThresholdDbfs is < -100 or >= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.SpeechThresholdDbfs, "语音门限必须落在 [-100, 0) dBFS。");
        }

        if (options.SilenceGateDbfs is < -100 or >= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.SilenceGateDbfs, "静音门限必须落在 [-100, 0) dBFS。");
        }

        if (options.EndSilence <= TimeSpan.Zero || options.FirstSegmentEndSilence <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "断句门限必须为正。");
        }

        if (options.MaxSegment <= options.EndSilence)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxSegment, "最长段必须大于断句门限。");
        }

        if (options.MinSpeech <= TimeSpan.Zero || options.MinSpeech >= options.MaxSegment)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinSpeech, "最短有效时长必须为正且小于最长段。");
        }

        if (options.PreRoll < TimeSpan.Zero || options.TailSilence < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "预卷与段尾静音不能为负。");
        }

        if (options.SilenceGateHold <= TimeSpan.Zero || options.SilenceGateResume <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "静音保持与恢复时长必须为正。");
        }
    }
}
