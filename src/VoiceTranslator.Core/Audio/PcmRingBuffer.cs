namespace VoiceTranslator.Core.Audio;

/// <summary>
/// 单生产者 / 单消费者 PCM 环形缓冲（docs/音频链路设计.md §3）：
/// 采集回调写、切句线程读。写满时丢弃最旧数据而不是阻塞写入方（D-02 延迟优先），
/// 丢弃量可从 <see cref="DroppedBytes"/> 读出并计入日志（NFR-04、NFR-11）。
/// 临界区只有一次内存拷贝，不做任何 I/O、日志或等待，因此可在采集回调中调用。
/// </summary>
public sealed class PcmRingBuffer
{
    private readonly object _gate = new();
    private readonly byte[] _buffer;
    private int _read;
    private int _write;
    private int _available;
    private long _totalWritten;
    private long _dropped;

    /// <param name="capacityBytes">容量（字节）；16kHz 单声道 16bit 下每秒 32000 字节。</param>
    public PcmRingBuffer(int capacityBytes)
    {
        if (capacityBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), capacityBytes, "环形缓冲容量必须为正数。");
        }

        _buffer = new byte[capacityBytes];
    }

    /// <summary>容量（字节）。</summary>
    public int Capacity => _buffer.Length;

    /// <summary>当前可读字节数。</summary>
    public int AvailableBytes
    {
        get
        {
            lock (_gate)
            {
                return _available;
            }
        }
    }

    /// <summary>累计写入字节数（含随后被丢弃的最旧数据），用于换算会话时间偏移。</summary>
    public long TotalWrittenBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalWritten;
            }
        }
    }

    /// <summary>因写满被丢弃的最旧字节数。</summary>
    public long DroppedBytes
    {
        get
        {
            lock (_gate)
            {
                return _dropped;
            }
        }
    }

    /// <summary>
    /// 写入数据；剩余空间不足时先丢弃最旧数据腾出空间，绝不阻塞调用方。
    /// 单次写入不得超过容量（超过即调用方逻辑错误）。
    /// </summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > _buffer.Length)
        {
            throw new ArgumentException($"单次写入 {data.Length} 字节超过缓冲容量 {_buffer.Length} 字节。", nameof(data));
        }

        lock (_gate)
        {
            var overflow = _available + data.Length - _buffer.Length;
            if (overflow > 0)
            {
                _read = (_read + overflow) % _buffer.Length;
                _available -= overflow;
                _dropped += overflow;
            }

            var first = Math.Min(data.Length, _buffer.Length - _write);
            data[..first].CopyTo(_buffer.AsSpan(_write));
            if (data.Length > first)
            {
                data[first..].CopyTo(_buffer);
            }

            _write = (_write + data.Length) % _buffer.Length;
            _available += data.Length;
            _totalWritten += data.Length;
        }
    }

    /// <summary>读取至多 <paramref name="destination"/>.Length 字节，返回实际读到的字节数（无数据时为 0）。</summary>
    public int Read(Span<byte> destination)
    {
        lock (_gate)
        {
            var count = Math.Min(destination.Length, _available);
            if (count == 0)
            {
                return 0;
            }

            var first = Math.Min(count, _buffer.Length - _read);
            _buffer.AsSpan(_read, first).CopyTo(destination[..first]);
            if (count > first)
            {
                _buffer.AsSpan(0, count - first).CopyTo(destination[first..]);
            }

            _read = (_read + count) % _buffer.Length;
            _available -= count;
            return count;
        }
    }
}
