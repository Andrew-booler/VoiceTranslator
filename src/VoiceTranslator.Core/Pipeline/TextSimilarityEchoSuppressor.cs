namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 回声抑制策略 ②：文本相似度去重（D-17）。时间窗漏掉（设备时延漂移、积压导致播放区间偏移）时，
/// 已播内容仍会以文本形式留下指纹：新段原文与近期已播段的原文或译文高度相似即判为回声。
/// 相似度取归一化后字符二元组的包含度，对中文无需分词、对英文不受大小写与标点影响。
/// 过短文本（归一化后 &lt; <see cref="MinNormalizedLength"/> 字符）误判率高，只靠时间窗判定。
/// </summary>
public sealed class TextSimilarityEchoSuppressor : IEchoSuppressor
{
    /// <summary>相似度阈值，达到即判为回声（默认 0.8，与 Q-04 一并调参）。</summary>
    public const double DefaultThreshold = 0.8;

    /// <summary>已播记录的有效回溯时长（默认 15 秒），超出即不再参与文本比对。</summary>
    public static readonly TimeSpan DefaultLookback = TimeSpan.FromSeconds(15);

    /// <summary>保留的播放记录条数上限，超出后丢弃最旧记录（默认 32 段）。</summary>
    public const int DefaultCapacity = 32;

    /// <summary>参与文本比对的最短归一化长度；更短的文本（如「好的」「OK」）只靠时间窗。</summary>
    public const int MinNormalizedLength = 4;

    /// <summary>记录终点相对采集时刻的未来容忍量，吸收「播放登记略晚于采集结束」的抖动（默认 500ms）。</summary>
    public static readonly TimeSpan DefaultFutureGuard = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private readonly Queue<PlaybackRecord> _records = new();
    private readonly double _threshold;
    private readonly TimeSpan _lookback;
    private readonly TimeSpan _futureGuard;
    private readonly int _capacity;

    /// <param name="threshold">相似度阈值，默认 <see cref="DefaultThreshold"/>。</param>
    /// <param name="lookback">已播记录的回溯时长，默认 <see cref="DefaultLookback"/>。</param>
    /// <param name="capacity">保留的播放记录条数，默认 <see cref="DefaultCapacity"/>。</param>
    /// <param name="futureGuard">记录终点相对采集时刻的未来容忍量，默认 <see cref="DefaultFutureGuard"/>。</param>
    public TextSimilarityEchoSuppressor(
        double threshold = DefaultThreshold,
        TimeSpan? lookback = null,
        int capacity = DefaultCapacity,
        TimeSpan? futureGuard = null)
    {
        if (threshold is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "相似度阈值必须落在 (0, 1]。");
        }

        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "播放记录容量必须为正数。");
        }

        _threshold = threshold;
        _lookback = lookback ?? DefaultLookback;
        _futureGuard = futureGuard ?? DefaultFutureGuard;
        _capacity = capacity;
    }

    /// <inheritdoc />
    public void RegisterPlayback(PlaybackRecord playback)
    {
        lock (_gate)
        {
            while (_records.Count >= _capacity)
            {
                _records.Dequeue();
            }

            _records.Enqueue(playback);
        }
    }

    /// <inheritdoc />
    public EchoDecision Evaluate(string sourceText, TimeSpan capturedAt)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            return EchoDecision.Accept;
        }

        var normalized = Normalize(sourceText);
        if (normalized.Length < MinNormalizedLength)
        {
            return EchoDecision.Accept;
        }

        lock (_gate)
        {
            foreach (var record in _records)
            {
                // 只与「已经播过、且在回溯范围内」的内容比对；更早的播放与本次回声无关。
                if (capturedAt - record.EndAt > _lookback)
                {
                    continue;
                }

                if (record.EndAt - capturedAt > _futureGuard)
                {
                    continue;
                }

                if (Similarity(normalized, Normalize(record.SourceText)) >= _threshold ||
                    Similarity(normalized, Normalize(record.TranslatedText)) >= _threshold)
                {
                    return EchoDecision.Suppressed(EchoSuppressionStrategy.TextSimilarity);
                }
            }
        }

        return EchoDecision.Accept;
    }

    /// <summary>归一化：只保留字母与数字并统一小写，去掉空格、标点与符号。</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var buffer = new char[text.Length];
        var length = 0;
        foreach (var ch in text)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                continue;
            }

            buffer[length++] = char.ToLowerInvariant(ch);
        }

        return new string(buffer, 0, length);
    }

    /// <summary>
    /// 字符二元组包含度：公共二元组数 / 较短文本的二元组数。
    /// 取包含度而非 Jaccard，是为了让「回声只被识别出一部分」也能达到阈值；
    /// 归一化后不足 2 字符的文本退化为全等比较。
    /// </summary>
    private static double Similarity(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return 0;
        }

        if (left.Length < 2 || right.Length < 2)
        {
            return string.Equals(left, right, StringComparison.Ordinal) ? 1 : 0;
        }

        var rightBigrams = CountBigrams(right);
        var common = 0;
        foreach (var (bigram, count) in CountBigrams(left))
        {
            if (rightBigrams.TryGetValue(bigram, out var other))
            {
                common += Math.Min(count, other);
            }
        }

        var shorter = Math.Min(left.Length, right.Length) - 1;
        return shorter == 0 ? 0 : (double)common / shorter;
    }

    private static Dictionary<ushort, int> CountBigrams(string text)
    {
        var bigrams = new Dictionary<ushort, int>(text.Length - 1);
        for (var i = 0; i < text.Length - 1; i++)
        {
            var key = (ushort)((text[i] << 8) | text[i + 1]);
            bigrams[key] = bigrams.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        return bigrams;
    }
}
