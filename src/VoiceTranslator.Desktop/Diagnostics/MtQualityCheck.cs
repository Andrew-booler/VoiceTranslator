using System.Text;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 翻译质量评测（`--eval-mt [对数] [--long]`）：用 FLEURS 同一句子 id 的中英参照互译对比，
/// 计算 chrF（字符 n-gram，β=2）与编辑相似度，并把每句明细写成 TSV 便于人工复核。
/// 这是**机器参照评测**：参照是人工译文，模型措辞不同即使语义正确也会扣分；只说明相对质量，不等于人工评分。
/// `--long` 另外用 100/300/600 字的长句做截断检查（长句问题的取证）。
/// </summary>
internal static class MtQualityCheck
{
    private static readonly string[] LongSamples =
    {
        "国务院发展研究中心市场经济研究所副所长邓郁松指出，保障房建设需要与地方财政能力相匹配，"
        + "过度依赖土地出让收入会放大地方债务风险，因此应建立长期稳定的资金渠道，并允许不同城市根据人口流入情况调整供给节奏。",
    };

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        var count = args.Skip(1).Where(a => int.TryParse(a, out _)).Select(int.Parse).DefaultIfEmpty(20).First();
        var corpusRoot = ParseCorpusRoot(args) ?? Path.Combine(Environment.CurrentDirectory, "voiceData");
        var providers = configuration.Providers;
        var translator = new AliyunTranslator(providers.Mt.ApiKey, providers.Mt.Type);

        if (args.Any(a => a.Equals("--long", StringComparison.OrdinalIgnoreCase)))
        {
            await RunLongAsync(translator);
            return 0;
        }

        var pairs = LoadPairs(corpusRoot, Math.Clamp(count, 1, 300));
        if (pairs.Count == 0)
        {
            Console.WriteLine($"[mt-quality] 未找到可配对的中英句子（语料目录：{corpusRoot}）。");
            return 2;
        }

        var outputDir = Path.Combine(Environment.CurrentDirectory, "artifacts", "eval");
        Directory.CreateDirectory(outputDir);
        var outputPath = Path.Combine(outputDir, $"mt-quality-{DateTime.Now:yyyyMMdd-HHmmss}.tsv");
        var lines = new List<string> { "sentence_id\tdirection\treference\thypothesis\tchrf\tedit_similarity\tstatus" };
        var enToZh = new List<double>();
        var zhToEn = new List<double>();
        var edits = new List<double>();
        var failed = 0;

        Console.WriteLine($"[mt-quality] 语料：{corpusRoot}｜配对 {pairs.Count} 句｜模型：Aliyun MT（{providers.Mt.Type}）");
        foreach (var (id, english, chinese) in pairs)
        {
            var (zhHyp, zhOk) = await TranslateAsync(translator, english, Language.En, Language.Zh);
            var (enHyp, enOk) = await TranslateAsync(translator, chinese, Language.Zh, Language.En);

            var zhScore = zhOk ? ChrF(zhHyp, chinese) : 0;
            var enScore = enOk ? ChrF(enHyp, english) : 0;
            var zhEdit = zhOk ? EditSimilarity(zhHyp, chinese) : 0;
            var enEdit = enOk ? EditSimilarity(enHyp, english) : 0;

            if (zhOk)
            {
                enToZh.Add(zhScore);
            }
            else
            {
                failed++;
            }

            if (enOk)
            {
                zhToEn.Add(enScore);
                edits.Add(enEdit);
            }
            else
            {
                failed++;
            }

            if (zhOk)
            {
                edits.Add(zhEdit);
            }

            lines.Add($"{id}\ten->zh\t{Escape(chinese)}\t{Escape(zhHyp)}\t{zhScore:F2}\t{zhEdit:F4}\t{(zhOk ? "ok" : "failed")}");
            lines.Add($"{id}\tzh->en\t{Escape(english)}\t{Escape(enHyp)}\t{enScore:F2}\t{enEdit:F4}\t{(enOk ? "ok" : "failed")}");

            Console.WriteLine($"[mt-quality] {id} en→zh chrF={zhScore:F2}{(zhOk ? string.Empty : "（失败）")}｜zh→en chrF={enScore:F2}{(enOk ? string.Empty : "（失败）")}");
        }

        File.WriteAllLines(outputPath, lines, new UTF8Encoding(false));
        var sample = $"en→zh 有效 {enToZh.Count} 句｜zh→en 有效 {zhToEn.Count} 句｜失败调用 {failed} 次（不计入均值）";
        Console.WriteLine(enToZh.Count > 0 && zhToEn.Count > 0
            ? $"[mt-quality] 汇总：en→zh chrF 均值={enToZh.Average():F2}｜zh→en chrF 均值={zhToEn.Average():F2}｜编辑相似度均值={edits.Average():F4}｜{sample}"
            : $"[mt-quality] 汇总：有效样本不足（{sample}），不给出均值。");
        Console.WriteLine($"[mt-quality] 明细：{outputPath}");
        Console.WriteLine("[mt-quality] 局限：参照为人工译文，措辞不同即扣分；FLEURS 以新闻/维基句为主，领域窄；chrF 对中文分词与语序不敏感。");
        return failed == 0 ? 0 : 3;
    }

    private static async Task RunLongAsync(ITranslator translator)
    {
        Console.WriteLine("[mt-quality] 长句截断检查（zh→en）：");
        var sentence = LongSamples[0];
        var (first, firstOk) = await TranslateAsync(translator, sentence, Language.Zh, Language.En);
        Console.WriteLine($"  输入 {sentence.Length} 字｜译文 {first.Length} 字符｜耗时 {_lastLatency:F0}ms{(firstOk ? string.Empty : "（失败）")}｜结尾：…{Tail(first, 40)}");

        // 同一段拼接成 3 倍、6 倍，观察是否报错、输出是否被截断。
        foreach (var repeats in new[] { 3, 6 })
        {
            var input = string.Concat(Enumerable.Repeat(sentence, repeats));
            var (hyp, ok) = await TranslateAsync(translator, input, Language.Zh, Language.En);
            Console.WriteLine($"  输入 {input.Length} 字（{repeats} 段拼接）｜译文 {hyp.Length} 字符｜耗时 {_lastLatency:F0}ms{(ok ? string.Empty : "（失败）")}｜结尾：…{Tail(hyp, 40)}");
        }

        Console.WriteLine("  口径：段翻译超时为 1200ms（SegmentTimeouts.Default），这里只测供应商本身的往返耗时，不含排队与闸门等待。");
    }

    /// <summary>最近一次翻译耗时（毫秒）：--long 用来对照 1200ms 的段翻译超时。</summary>
    private static double _lastLatency;

    private const int PacingMilliseconds = 400;

    private static async Task<(string Text, bool Ok)> TranslateAsync(
        ITranslator translator,
        string text,
        Language from,
        Language to)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await translator.TranslateAsync(text, from, to, CancellationToken.None);
                _lastLatency = watch.Elapsed.TotalMilliseconds;
                await Task.Delay(PacingMilliseconds); // 评测按 ~2.5 QPS 控速，避免触发供应商限流（429）污染样本
                return (result, true);
            }
            catch (Exception ex) when (attempt < 3 && IsRateLimited(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(3 * (attempt + 1)));
            }
            catch (Exception ex)
            {
                _lastLatency = watch.Elapsed.TotalMilliseconds;
                await Task.Delay(PacingMilliseconds);
                return ($"[失败] {ex.GetType().Name}: {ex.Message}", false);
            }
        }
    }

    private static bool IsRateLimited(Exception error)
        => error.Message.Contains("429", StringComparison.Ordinal)
           || error.Message.Contains("limit_requests", StringComparison.Ordinal)
           || error.Message.Contains("Throttling", StringComparison.OrdinalIgnoreCase);

    private static List<(int Id, string English, string Chinese)> LoadPairs(string corpusRoot, int count)
    {
        var english = LoadTsv(Path.Combine(corpusRoot, "fleurs_en.tsv"));
        var chinese = LoadTsv(Path.Combine(corpusRoot, "fleurs_cn.tsv"));
        return english.Keys
            .Intersect(chinese.Keys)
            .OrderBy(id => id)
            .Take(count)
            .Select(id => (id, english[id], chinese[id]))
            .ToList();
    }

    private static Dictionary<int, string> LoadTsv(string path)
    {
        var map = new Dictionary<int, string>();
        if (!File.Exists(path))
        {
            Console.WriteLine($"[mt-quality] 缺少语料文件：{path}");
            return map;
        }

        foreach (var line in File.ReadLines(path))
        {
            var columns = line.Split('\t');
            if (columns.Length < 3 || !int.TryParse(columns[0], out var id))
            {
                continue;
            }

            var text = columns[2].Trim();
            if (text.Length > 0 && !map.ContainsKey(id))
            {
                map[id] = text;
            }
        }

        return map;
    }

    /// <summary>chrF：字符 n-gram（n=1..6）平均精确率/召回率的 β=2 F 值；先去掉空白与标点并折叠大小写。</summary>
    internal static double ChrF(string hypothesis, string reference, int order = 6, double beta = 2)
    {
        var hyp = Normalize(hypothesis);
        var refText = Normalize(reference);
        if (hyp.Length == 0 || refText.Length == 0)
        {
            return 0;
        }

        double precisionSum = 0;
        double recallSum = 0;
        var orders = 0;

        for (var n = 1; n <= order; n++)
        {
            var hypGrams = Grams(hyp, n);
            var refGrams = Grams(refText, n);
            if (hypGrams.Count == 0 || refGrams.Count == 0)
            {
                continue;
            }

            var matches = hypGrams.Sum(pair => refGrams.TryGetValue(pair.Key, out var refCount) ? Math.Min(pair.Value, refCount) : 0);
            precisionSum += (double)matches / hypGrams.Values.Sum();
            recallSum += (double)matches / refGrams.Values.Sum();
            orders++;
        }

        if (orders == 0)
        {
            return 0;
        }

        var precision = precisionSum / orders;
        var recall = recallSum / orders;
        return precision + recall == 0 ? 0 : (1 + beta * beta) * precision * recall / (beta * beta * precision + recall);
    }

    private static Dictionary<string, int> Grams(string text, int n)
    {
        var grams = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index + n <= text.Length; index++)
        {
            var gram = text.Substring(index, n);
            grams[gram] = grams.TryGetValue(gram, out var existing) ? existing + 1 : 1;
        }

        return grams;
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    /// <summary>编辑相似度 = 1 - 编辑距离 / 最长长度（0～1）。</summary>
    private static double EditSimilarity(string hypothesis, string reference)
    {
        var a = Normalize(hypothesis);
        var b = Normalize(reference);
        if (a.Length == 0 || b.Length == 0)
        {
            return a.Length == b.Length ? 1 : 0;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        var distance = previous[b.Length];
        return 1 - (double)distance / Math.Max(a.Length, b.Length);
    }

    private static string Escape(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static string Tail(string text, int length) => text.Length <= length ? text : text[^length..];

    private static string? ParseCorpusRoot(string[] args)
    {
        for (var index = 1; index + 1 < args.Length; index++)
        {
            if (args[index].Equals("--corpus", StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}
