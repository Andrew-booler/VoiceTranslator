namespace VoiceTranslator.Core.Eval;

/// <summary>
/// 一条识别结果相对参考文本的编辑量：<see cref="Edits"/> 为最小编辑距离（插入 + 删除 + 替换），
/// <see cref="ReferenceUnits"/> 为参考文本的单元数（CER 按字、WER 按词）。
/// </summary>
public readonly record struct TextErrorCount(int Edits, int ReferenceUnits)
{
    /// <summary>参考文本为空时错误率无定义：返回 0，并在汇总时按 <see cref="HasReference"/> 排除该条。</summary>
    public double Rate => ReferenceUnits == 0 ? 0 : (double)Edits / ReferenceUnits;

    public bool HasReference => ReferenceUnits > 0;
}

/// <summary>
/// M2 评测的文本指标口径（docs/测试策略.md）：中文 CER、英文 WER 与最近秩百分位。
/// 归一化规则集中在此，保证同一份冻结清单每次跑出可比较的数字：
/// CER 只保留字母与数字（含汉字）并统一小写；WER 按空白切词、保留词内撇号（japan's），其余标点视为分隔符。
/// 指标只反映「识别文本 vs 参考转写」，不含翻译质量，也不替代人工判定。
/// </summary>
public static class TextMetrics
{
    /// <summary>CER 归一化：去掉空白、标点与符号，只保留字母与数字，并统一小写。</summary>
    public static string NormalizeForCer(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var buffer = new char[text.Length];
        var length = 0;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer, 0, length);
    }

    /// <summary>WER 切词：小写化，撇号保留在词内，其余非字母数字字符一律作为分隔符。</summary>
    public static IReadOnlyList<string> TokenizeForWer(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var buffer = new char[text.Length];
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (char.IsLetterOrDigit(ch))
            {
                buffer[index] = char.ToLowerInvariant(ch);
            }
            else
            {
                buffer[index] = ch is '\'' or '\u2019' ? '\'' : ' ';
            }
        }

        var tokens = new List<string>();
        foreach (var raw in new string(buffer).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('\'');
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    /// <summary>中文 CER：按字计算编辑距离，分母为参考文本归一化后的字数。</summary>
    public static TextErrorCount Cer(string? reference, string? hypothesis)
    {
        var normalizedReference = NormalizeForCer(reference);
        var normalizedHypothesis = NormalizeForCer(hypothesis);
        return new TextErrorCount(
            Levenshtein(normalizedReference.ToCharArray(), normalizedHypothesis.ToCharArray()),
            normalizedReference.Length);
    }

    /// <summary>英文 WER：按词计算编辑距离，分母为参考文本的词数。</summary>
    public static TextErrorCount Wer(string? reference, string? hypothesis)
    {
        var referenceTokens = TokenizeForWer(reference);
        var hypothesisTokens = TokenizeForWer(hypothesis);
        return new TextErrorCount(
            Levenshtein(referenceTokens, hypothesisTokens),
            referenceTokens.Count);
    }

    /// <summary>最小编辑距离（插入、删除、替换代价均为 1），只保留两行滚动缓冲。</summary>
    public static int Levenshtein<T>(IReadOnlyList<T> left, IReadOnlyList<T> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.Count == 0)
        {
            return right.Count;
        }

        if (right.Count == 0)
        {
            return left.Count;
        }

        var previous = new int[right.Count + 1];
        var current = new int[right.Count + 1];
        for (var column = 0; column <= right.Count; column++)
        {
            previous[column] = column;
        }

        var comparer = EqualityComparer<T>.Default;
        for (var row = 1; row <= left.Count; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Count; column++)
            {
                var substitution = previous[column - 1] + (comparer.Equals(left[row - 1], right[column - 1]) ? 0 : 1);
                var insertion = current[column - 1] + 1;
                var deletion = previous[column] + 1;
                current[column] = Math.Min(substitution, Math.Min(insertion, deletion));
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Count];
    }

    /// <summary>最近秩百分位（nearest-rank）：分位数取排序后第 ceil(p×n) 个样本，样本量小也不会插值出虚假精度。</summary>
    public static double Percentile(IReadOnlyCollection<double> values, double percentile)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new ArgumentException("没有样本，无法计算百分位。", nameof(values));
        }

        if (percentile is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), percentile, "百分位必须落在 0～100。");
        }

        var sorted = values.OrderBy(value => value).ToArray();
        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }
}
