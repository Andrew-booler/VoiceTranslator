namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 定稿文本的句子拆分（只用于强制截断与停止尾段）。
///
/// 服务端 <c>finish-task</c> 回吐的是一整块定稿文本，里面可能有两三句；整块送翻会让一条字幕里出现多句，
/// 截断点也容易落在句中。这里只按句末标点切分，不改写、不合并任何字词：
/// 拆出的每一句都还是服务端原文，可以独立送翻与计 SL。
/// 自然断句（<c>sentence_end</c>）路径不使用本类，避免改动已经稳定的实时断句行为。
/// </summary>
public static class SentenceTextSplitter
{
    /// <summary>句末标点后允许紧跟的收尾符号，切分点要越过它们（引号/括号仍属于前一句）。</summary>
    private static readonly char[] ClosingCharacters =
    [
        '"', '\'', '”', '’', '）', ')', '」', '』', '】', ']', '}',
    ];

    /// <summary>
    /// 英文里常见的缩写：这类词后的句点不是句末，不在这里切分（避免把「Mr. Smith」切成两条字幕）。
    /// 单个字母（如「I.」「U.S.」里的字母）同样按缩写处理。
    /// </summary>
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "st", "jr", "sr", "prof", "vs", "etc", "inc", "ltd", "co", "fig", "approx", "no",
    };

    /// <summary>
    /// 按句末标点把文本拆成若干句，保持原顺序与原文；没有句末标点时返回原文一句。
    /// 空文本返回空列表。
    /// </summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var trimmed = text.Trim();
        var pieces = new List<string>();
        var start = 0;
        var index = 0;

        while (index < trimmed.Length)
        {
            if (!IsSentenceEnd(trimmed, index))
            {
                index++;
                continue;
            }

            var end = index + 1;
            while (end < trimmed.Length && IsClosing(trimmed[end]))
            {
                end++;
            }

            var piece = trimmed[start..end].Trim();
            if (piece.Length > 0)
            {
                pieces.Add(piece);
            }

            start = end;
            while (start < trimmed.Length && char.IsWhiteSpace(trimmed[start]))
            {
                start++;
            }

            index = start;
        }

        var rest = start < trimmed.Length ? trimmed[start..].Trim() : string.Empty;
        if (rest.Length > 0)
        {
            pieces.Add(rest);
        }

        return pieces.Count == 0 ? [trimmed] : pieces;
    }

    private static bool IsSentenceEnd(string text, int index)
    {
        switch (text[index])
        {
            case '。':
            case '！':
            case '？':
            case '!':
            case '?':
                return true;
            case '.':
                // 小数点（3.5）后面紧跟数字，不是句末；后面没有空白/收尾符号也不是句末（如 U.S.News）。
                if (index + 1 < text.Length && !char.IsWhiteSpace(text[index + 1]) && !IsClosing(text[index + 1]))
                {
                    return false;
                }

                return !IsAbbreviation(text, index);
            default:
                return false;
        }
    }

    private static bool IsAbbreviation(string text, int index)
    {
        var begin = index - 1;
        while (begin >= 0 && (char.IsLetterOrDigit(text[begin]) || text[begin] == '.'))
        {
            begin--;
        }

        var word = text[(begin + 1)..index];
        if (word.Length == 0)
        {
            return false;
        }

        // 单个字母（I. / A.）与带点的缩写（U.S. / e.g.）都不当作句末。
        return word.Length == 1 || word.Contains('.') || Abbreviations.Contains(word);
    }

    private static bool IsClosing(char value) => Array.IndexOf(ClosingCharacters, value) >= 0;
}
