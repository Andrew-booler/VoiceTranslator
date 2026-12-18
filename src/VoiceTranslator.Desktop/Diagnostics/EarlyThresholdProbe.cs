using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 提前送翻参数实验（`--verify-early-threshold`）：对比 <c>max_sentence_silence</c> 取 300 / 400 / 500ms 时，
/// 服务端断句结果对「送翻单元」与译文质量的影响，用来选定默认值。
/// 样本取 FLEURS 中英平行句（zh 音频 3～6.5s），每样本 3 句、句间插入固定静音拼接，1:1 实时送入同一个识别任务，
/// 全程延迟 finish-task，逐句记录终结时刻；随后对同一份识别文本分别做「整段翻译」与「按单元分段翻译」，
/// 用 FLEURS 英文参照算 chrF 对比。
/// 只做参数取证：不改生产管线，也不代表识别准确率本身。
/// </summary>
internal static class EarlyThresholdProbe
{
    /// <summary>100ms 帧：16kHz / 单声道 / 16bit。</summary>
    private const int FrameBytes = 3200;

    private const int FrameIntervalMs = 100;

    /// <summary>MT 控速（约 2.5 QPS），避免限流污染样本。</summary>
    private const int MtPacingMs = 400;

    /// <summary>「短单元」判据：有效字符（字母或数字）少于该值视为过碎，会破坏译文上下文。</summary>
    private const int ShortUnitChars = 5;

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        var options = Options.Parse(args);
        var asr = configuration.Providers.Asr;
        var mt = configuration.Providers.Mt;

        Console.WriteLine("[early-th] 提前送翻阈值实验：max_sentence_silence 对切句与译文质量的影响（真实调用）");

        var samples = LoadSamples(options);
        if (samples.Count == 0)
        {
            Console.WriteLine(
                $"[early-th] FAIL：没有满足条件的样本（音频目录 {options.WavRoot}，句长 {options.MinSeconds}～{options.MaxSeconds}s）。");
            return 1;
        }

        Console.WriteLine(
            $"[early-th] 样本 {samples.Count} 个｜每样本 3 句｜句间静音 {options.PauseMs}ms｜阈值 {string.Join("/", options.Thresholds)}ms");
        foreach (var sample in samples)
        {
            Console.WriteLine(
                $"[early-th]   {sample.Name}：{sample.Audio.Duration.TotalSeconds:F2}s｜句界 {string.Join(" / ", sample.SentenceEndsMs.Select(value => $"{value:F0}ms"))}"
                + $"｜句 id {string.Join(",", sample.SentenceIds)}");
        }

        if (options.DryRun)
        {
            Console.WriteLine("[early-th] --dry-run：只验证样本构造，不建连、不调用供应商。");
            return 0;
        }

        if (!asr.HasApiKey || !mt.HasApiKey)
        {
            Console.WriteLine("[early-th] FAIL：需要 providers.asr 与 providers.mt 的密钥。");
            return 1;
        }

        if (!string.Equals(asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[early-th] FAIL：providers.asr.type={asr.Type}，本探针只实现 aliyun（fun-asr-realtime）。");
            return 1;
        }

        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint)
            ? AliyunSpeechRecognizer.DefaultEndpoint
            : new Uri(asr.Endpoint);
        var translator = new AliyunTranslator(mt.ApiKey, mt.Type);
        var runs = new List<RunMetrics>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));

        foreach (var sample in samples)
        {
            Console.WriteLine();
            Console.WriteLine($"[early-th] ===== {sample.Name}｜参考 {sample.SentenceCount} 句 =====");

            foreach (var threshold in options.Thresholds)
            {
                var outcome = await RunAsrAsync(endpoint, asr.ApiKey, sample.Pcm, threshold, timeout.Token);
                if (outcome is null)
                {
                    Console.WriteLine($"[early-th]   阈值 {threshold}ms：识别失败，跳过该条件。");
                    continue;
                }

                var units = outcome.Units.Where(unit => unit.Text.Length > 0).ToArray();
                var unitMetrics = new List<UnitMetric>();
                foreach (var unit in units)
                {
                    var (boundaryIndex, lagMs) = MatchBoundary(unit.EndAt, sample.SentenceEndsMs);
                    unitMetrics.Add(new UnitMetric(
                        unit.SentenceId,
                        CountLetters(unit.Text),
                        unit.Text,
                        unit.EndAt is { } end ? end.TotalMilliseconds : null,
                        boundaryIndex,
                        lagMs));
                }

                var wholeHyp = await TranslateAsync(translator, string.Concat(units.Select(unit => unit.Text)));
                var segments = new List<string>(units.Length);
                var translateFailed = !wholeHyp.Ok;
                foreach (var unit in units)
                {
                    var (text, ok) = await TranslateAsync(translator, unit.Text);
                    translateFailed |= !ok;
                    segments.Add(text);
                }

                var chrfSeg = MtQualityCheck.ChrF(string.Join(" ", segments), sample.EnRef);
                var chrfWhole = MtQualityCheck.ChrF(wholeHyp.Text, sample.EnRef);

                var firstText = units.Where(unit => unit.FirstTextAt is not null).Select(unit => unit.FirstTextAt!.Value).DefaultIfEmpty().Min();
                var firstEnd = units.Where(unit => unit.EndAt is not null).Select(unit => unit.EndAt!.Value).DefaultIfEmpty().Min();
                var hasFirstText = units.Any(unit => unit.FirstTextAt is not null);
                var hasFirstEnd = units.Any(unit => unit.EndAt is not null);
                var lags = unitMetrics.Where(unit => unit.LagMs is not null).Select(unit => Math.Abs(unit.LagMs!.Value)).ToArray();

                var metrics = new RunMetrics(
                    sample.Name,
                    threshold,
                    sample.SentenceCount,
                    units.Length,
                    units.Length == 0 ? 0 : units.Average(unit => CountLetters(unit.Text)),
                    unitMetrics.Count(unit => unit.Chars < ShortUnitChars),
                    hasFirstText ? firstText.TotalMilliseconds : null,
                    hasFirstEnd ? (outcome.AudioSeconds * 1000 - firstEnd.TotalMilliseconds) : null,
                    lags.Length == 0 ? null : lags.Average(),
                    chrfSeg,
                    chrfWhole,
                    translateFailed,
                    unitMetrics);
                runs.Add(metrics);
                PrintRun(metrics, outcome);
            }
        }

        PrintSummary(runs, options.Thresholds);
        WriteTsv(runs);
        return runs.Count > 0 ? 0 : 2;
    }

    private static void PrintRun(RunMetrics metrics, AsrRun outcome)
    {
        Console.WriteLine(
            $"[early-th]   阈值 {metrics.Threshold}ms｜音频 {outcome.AudioSeconds:F2}s｜单元 {metrics.UnitCount} 个（参考 {metrics.ReferenceCount} 句）"
            + $"｜平均 {metrics.MeanUnitChars:F1} 字｜短单元 {metrics.ShortUnits}/{metrics.UnitCount}"
            + $"｜首字 {(metrics.FirstTextMs is { } first ? $"+{first:F0}ms" : "未出现")}"
            + $"｜首个终结提前 {(metrics.FirstEndLeadMs is { } lead ? $"{lead:F0}ms" : "未出现")}"
            + $"｜终结平均滞后 {(metrics.MeanLagMs is { } lag ? $"{lag:F0}ms" : "—")}");

        foreach (var unit in metrics.Units)
        {
            var boundary = unit.BoundaryIndex is { } index ? $"边界 {index + 1}" : "未匹配边界";
            var unitLag = unit.LagMs is { } value ? $"{value:+0;-0;0}ms" : "—";
            Console.WriteLine(
                $"[early-th]     单元 {unit.Id}：{unit.Chars} 字｜结束 {unit.EndMs?.ToString("F0") ?? "—"}ms"
                + $"｜{boundary}｜滞后 {unitLag}｜「{Truncate(unit.Text)}」");
        }

        Console.WriteLine(
            $"[early-th]     分段 chrF={metrics.ChrFSeg:F2}｜整段 chrF={metrics.ChrFWhole:F2}"
            + $"｜差 {metrics.ChrFSeg - metrics.ChrFWhole:+0.00;-0.00;0.00}{(metrics.TranslateFailed ? "｜有翻译失败" : string.Empty)}");
    }

    private static void PrintSummary(IReadOnlyList<RunMetrics> runs, IReadOnlyList<int> thresholds)
    {
        Console.WriteLine();
        Console.WriteLine("[early-th] 汇总（单元数越接近参考句数说明切句越准；滞后=终结事件相对该句真实音频结束的时间差）");
        Console.WriteLine(
            "[early-th]   阈值 | 单元/参考 | 平均单元字数 | 短单元占比 | 首字延迟 | 首个终结提前 | 终结平均滞后 | 分段chrF | 整段chrF | chrF差");

        var summaries = new List<ThresholdSummary>();
        foreach (var threshold in thresholds)
        {
            var group = runs.Where(run => run.Threshold == threshold).ToArray();
            if (group.Length == 0)
            {
                continue;
            }

            var summary = new ThresholdSummary(
                threshold,
                group.Average(run => (double)run.UnitCount / run.ReferenceCount),
                group.Average(run => run.MeanUnitChars),
                group.Sum(run => run.ShortUnits) / (double)Math.Max(1, group.Sum(run => run.UnitCount)),
                group.Where(run => run.FirstTextMs is not null).Select(run => run.FirstTextMs!.Value).DefaultIfEmpty(double.NaN).Average(),
                group.Where(run => run.FirstEndLeadMs is not null).Select(run => run.FirstEndLeadMs!.Value).DefaultIfEmpty(double.NaN).Average(),
                group.Where(run => run.MeanLagMs is not null).Select(run => run.MeanLagMs!.Value).DefaultIfEmpty(double.NaN).Average(),
                group.Average(run => run.ChrFSeg),
                group.Average(run => run.ChrFWhole),
                group.Count(run => run.ChrFSeg > run.ChrFWhole),
                group.Length);
            summaries.Add(summary);

            Console.WriteLine(
                $"[early-th]   {threshold}ms | {summary.UnitRatio:F2} | {summary.MeanUnitChars:F1} | {summary.ShortRatio:P0} | "
                + $"{Format(summary.MeanFirstTextMs)} | {Format(summary.MeanFirstEndLeadMs)} | {Format(summary.MeanLagMs)} | "
                + $"{summary.MeanChrFSeg:F2} | {summary.MeanChrFWhole:F2} | {summary.MeanChrFSeg - summary.MeanChrFWhole:+0.00;-0.00;0.00}"
                + $"（分段更好 {summary.SegWins}/{summary.Runs}）");
        }

        if (summaries.Count == 0)
        {
            Console.WriteLine("[early-th] 无有效条件。");
            return;
        }

        // 选值规则（透明可复核）：先看分段 chrF 是否优于整段，再看切句是否接近参考句数，最后看终结滞后。
        var ranked = summaries
            .OrderByDescending(summary => summary.MeanChrFSeg)
            .ThenBy(summary => Math.Abs(summary.UnitRatio - 1))
            .ThenBy(summary => double.IsNaN(summary.MeanLagMs) ? double.MaxValue : summary.MeanLagMs)
            .ToArray();
        var best = ranked[0];
        Console.WriteLine(
            $"[early-th] 建议默认值：{best.Threshold}ms（规则：分段 chrF 最高 {best.MeanChrFSeg:F2}，"
            + $"其次单元数/参考句数偏离最小，再其次终结滞后最小）。候选排序：{string.Join(" > ", ranked.Select(item => $"{item.Threshold}ms"))}");
        Console.WriteLine(
            "[early-th] 说明：chrF 用 FLEURS 人工英译作参照，措辞不同即扣分；断句静音阈值仍需在真实会话里复核字幕后处理与回声抑制表现。");
    }

    private static void WriteTsv(IReadOnlyList<RunMetrics> runs)
    {
        if (runs.Count == 0)
        {
            return;
        }

        var directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "eval");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"early-threshold-{DateTime.Now:yyyyMMdd-HHmmss}.tsv");
        var lines = new List<string>
        {
            "sample\tthreshold_ms\tunit_id\tchars\tend_ms\tmatched_boundary\tlag_ms\ttext\tseg_chrf\twhole_chrf",
        };

        foreach (var run in runs)
        {
            foreach (var unit in run.Units)
            {
                lines.Add(
                    $"{run.Sample}\t{run.Threshold}\t{unit.Id}\t{unit.Chars}\t{unit.EndMs?.ToString("F0") ?? string.Empty}\t"
                    + $"{unit.BoundaryIndex?.ToString() ?? string.Empty}\t{unit.LagMs?.ToString("F0") ?? string.Empty}\t"
                    + $"{Escape(unit.Text)}\t{run.ChrFSeg:F2}\t{run.ChrFWhole:F2}");
            }
        }

        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        Console.WriteLine($"[early-th] 明细：{path}");
    }

    private static async Task<AsrRun?> RunAsrAsync(
        Uri endpoint,
        string apiKey,
        byte[] pcm,
        int maxSentenceSilence,
        CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");

        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early-th]   建连失败：{ex.GetType().Name}: {ex.Message}");
            return null;
        }

        var taskId = Guid.NewGuid().ToString("N");
        var events = new List<ObservedEvent>();
        var clock = new Stopwatch();

        try
        {
            var receiver = Task.Run(async () =>
            {
                while (true)
                {
                    var (kind, payload) = await ReceiveAsync(socket, cancellationToken);
                    if (kind != WebSocketMessageType.Text)
                    {
                        continue;
                    }

                    var at = clock.Elapsed;
                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    var eventName = root.GetProperty("header").TryGetProperty("event", out var eventElement)
                        ? eventElement.GetString()
                        : null;

                    int? sentenceId = null;
                    var sentenceBegin = false;
                    var sentenceEnd = false;
                    var text = string.Empty;
                    if (eventName == "result-generated")
                    {
                        TryReadSentence(root, out sentenceId, out sentenceBegin, out sentenceEnd, out text);
                    }

                    lock (events)
                    {
                        events.Add(new ObservedEvent(
                            eventName,
                            at,
                            sentenceId,
                            sentenceBegin,
                            sentenceEnd,
                            text,
                            eventName == "task-failed" ? ReadError(root) : null));
                    }

                    if (eventName is "task-finished" or "task-failed")
                    {
                        return;
                    }
                }
            }, cancellationToken);

            await SendJsonAsync(socket, new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "asr",
                    function = "recognition",
                    model = AliyunSpeechRecognizer.DefaultModel,
                    parameters = new Dictionary<string, object>
                    {
                        ["sample_rate"] = 16000,
                        ["format"] = "pcm",
                        ["max_sentence_silence"] = maxSentenceSilence,
                    },
                    input = new { },
                },
            }, cancellationToken);

            clock.Start();
            foreach (var chunk in Chunk(pcm, FrameBytes))
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
                await Task.Delay(FrameIntervalMs, cancellationToken);
            }

            var lastFrameAt = clock.Elapsed;
            await SendJsonAsync(socket, new
            {
                header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                payload = new { input = new { } },
            }, cancellationToken);

            await receiver;
            clock.Stop();

            ObservedEvent[] snapshot;
            lock (events)
            {
                snapshot = events.ToArray();
            }

            var failure = snapshot.FirstOrDefault(item => item.Name == "task-failed");
            if (failure is not null)
            {
                Console.WriteLine($"[early-th]   识别任务失败：{failure.Error}");
                return null;
            }

            return new AsrRun(lastFrameAt.TotalSeconds, BuildUnits(snapshot));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early-th]   识别异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 按 sentence_id 归并：一对一取该句最新完整文本（服务端语义）、首字时刻、终结时刻。
    /// 时间都换算成相对「首帧送达」的偏移，便于和句界直接比较。
    /// </summary>
    private static List<AsrUnit> BuildUnits(IReadOnlyList<ObservedEvent> events)
    {
        var firstFrameAt = events.Count > 0 ? events[0].At : TimeSpan.Zero;
        var result = new List<AsrUnit>();
        foreach (var group in events
                     .Where(item => item.Name == "result-generated" && item.SentenceId is not null)
                     .GroupBy(item => item.SentenceId!.Value)
                     .OrderBy(group => group.Key))
        {
            var firstText = group.FirstOrDefault(item => item.Text.Length > 0);
            var lastText = group.LastOrDefault(item => item.Text.Length > 0);
            var endAt = group.LastOrDefault(item => item.SentenceEnd)?.At;
            result.Add(new AsrUnit(
                group.Key,
                lastText?.Text ?? string.Empty,
                firstText is null ? null : firstText.At - firstFrameAt,
                endAt is { } end ? end - firstFrameAt : null));
        }

        return result;
    }

    /// <summary>把终结时刻匹配到最近的句界（会话内句界由样本拼接位置确定），返回句界序号与有符号滞后。</summary>
    private static (int? Index, double? LagMs) MatchBoundary(TimeSpan? endAt, IReadOnlyList<double> boundaries)
    {
        if (endAt is null || boundaries.Count == 0)
        {
            return (null, null);
        }

        var endMs = endAt.Value.TotalMilliseconds;
        var bestIndex = 0;
        var bestDelta = double.MaxValue;
        for (var index = 0; index < boundaries.Count; index++)
        {
            var delta = Math.Abs(endMs - boundaries[index]);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                bestIndex = index;
            }
        }

        return (bestIndex, endMs - boundaries[bestIndex]);
    }

    private static List<Sample> LoadSamples(Options options)
    {
        var zh = LoadTsv(Path.Combine(options.CorpusRoot, "fleurs_cn.tsv"));
        var en = LoadTsv(Path.Combine(options.CorpusRoot, "fleurs_en.tsv"));
        if (zh.Count == 0 || en.Count == 0)
        {
            return [];
        }

        if (!Directory.Exists(options.WavRoot))
        {
            Console.WriteLine($"[early-th] 音频目录不存在：{options.WavRoot}");
            return [];
        }

        var utterances = new List<Utterance>();
        foreach (var path in Directory.EnumerateFiles(options.WavRoot, "*.wav").OrderBy(item => item, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var dash = name.IndexOf('-');
            if (dash <= 0 || !int.TryParse(name[..dash], out var id))
            {
                continue;
            }

            if (!zh.TryGetValue(id, out var zhText) || !en.TryGetValue(id, out var enText))
            {
                continue;
            }

            PcmAudio audio;
            try
            {
                audio = WavPcmReader.Read(path);
            }
            catch (NotSupportedException)
            {
                continue;
            }

            var seconds = audio.Duration.TotalSeconds;
            if (seconds < options.MinSeconds || seconds > options.MaxSeconds)
            {
                continue;
            }

            utterances.Add(new Utterance(id, zhText, enText, audio));
        }

        var samples = new List<Sample>();
        for (var index = 0; index + 3 <= utterances.Count && samples.Count < options.Samples; index += 3)
        {
            samples.Add(BuildSample(samples.Count + 1, utterances.GetRange(index, 3), options.PauseMs));
        }

        return samples;
    }

    private static Sample BuildSample(int number, IReadOnlyList<Utterance> group, int pauseMs)
    {
        var pause = new byte[pauseMs * 32]; // 16kHz/16bit 单声道：32 字节/毫秒
        using var stream = new MemoryStream();
        var boundaries = new List<double>();
        double offsetMs = 0;

        for (var index = 0; index < group.Count; index++)
        {
            if (index > 0)
            {
                stream.Write(pause);
                offsetMs += pauseMs;
            }

            stream.Write(group[index].Audio.Pcm);
            offsetMs += group[index].Audio.Duration.TotalMilliseconds;
            boundaries.Add(offsetMs);
        }

        return new Sample(
            $"S{number:D2}",
            stream.ToArray(),
            boundaries.ToArray(),
            group.Count,
            group.Select(item => item.Id).ToArray(),
            string.Join(" ", group.Select(item => item.EnText)));
    }

    private static Dictionary<int, string> LoadTsv(string path)
    {
        var map = new Dictionary<int, string>();
        if (!File.Exists(path))
        {
            Console.WriteLine($"[early-th] 缺少语料文件：{path}");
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

    private static async Task<(string Text, bool Ok)> TranslateAsync(ITranslator translator, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await translator.TranslateAsync(text, Language.Zh, Language.En, CancellationToken.None);
                await Task.Delay(MtPacingMs);
                return (result, true);
            }
            catch (Exception ex) when (attempt < 3 && IsRateLimited(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(3 * (attempt + 1)));
            }
            catch (Exception ex)
            {
                await Task.Delay(MtPacingMs);
                return ($"[失败] {ex.GetType().Name}: {ex.Message}", false);
            }
        }
    }

    private static bool IsRateLimited(Exception error)
        => error.Message.Contains("429", StringComparison.Ordinal)
           || error.Message.Contains("limit_requests", StringComparison.Ordinal)
           || error.Message.Contains("Throttling", StringComparison.OrdinalIgnoreCase);

    private static int CountLetters(string text) => text.Count(char.IsLetterOrDigit);

    private static string Format(double value) => double.IsNaN(value) ? "—" : $"{value:F0}ms";

    private static string Escape(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "…";

    private static async Task SendJsonAsync(ClientWebSocket socket, object message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    private static async Task<(WebSocketMessageType Kind, byte[] Payload)> ReceiveAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return (result.MessageType, stream.ToArray());
            }
        }
    }

    private static IEnumerable<byte[]> Chunk(byte[] source, int size)
    {
        for (var offset = 0; offset < source.Length; offset += size)
        {
            var length = Math.Min(size, source.Length - offset);
            var chunk = new byte[length];
            Array.Copy(source, offset, chunk, 0, length);
            yield return chunk;
        }
    }

    private static void TryReadSentence(
        JsonElement root,
        out int? sentenceId,
        out bool sentenceBegin,
        out bool sentenceEnd,
        out string text)
    {
        sentenceId = null;
        sentenceBegin = false;
        sentenceEnd = false;
        text = string.Empty;

        if (!root.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("output", out var output)
            || !output.TryGetProperty("sentence", out var sentence))
        {
            return;
        }

        if (sentence.TryGetProperty("sentence_id", out var idElement) && idElement.TryGetInt32(out var id))
        {
            sentenceId = id;
        }

        if (sentence.TryGetProperty("sentence_begin", out var beginElement) && beginElement.ValueKind == JsonValueKind.True)
        {
            sentenceBegin = true;
        }

        if (sentence.TryGetProperty("sentence_end", out var endElement) && endElement.ValueKind == JsonValueKind.True)
        {
            sentenceEnd = true;
        }

        if (sentence.TryGetProperty("text", out var textElement) && textElement.GetString() is { } value)
        {
            text = value;
        }
    }

    private static string ReadError(JsonElement root)
    {
        var header = root.GetProperty("header");
        var code = header.TryGetProperty("error_code", out var codeElement) ? codeElement.GetString() : null;
        var message = header.TryGetProperty("error_message", out var messageElement) ? messageElement.GetString() : null;
        return $"{code}: {message}";
    }

    private sealed record Options(
        int Samples,
        int[] Thresholds,
        int PauseMs,
        double MinSeconds,
        double MaxSeconds,
        string CorpusRoot,
        string WavRoot,
        bool DryRun)
    {
        public static Options Parse(string[] args)
        {
            var samples = 6;
            var thresholds = new[] { 300, 400, 500 };
            var pauseMs = 350;
            var minSeconds = 3.0;
            var maxSeconds = 6.5;
            var corpusRoot = Path.Combine(Environment.CurrentDirectory, "voiceData");
            var wavRoot = Path.Combine(Environment.CurrentDirectory, "artifacts", "eval", "wav16k", "fleurs_cn");
            var dryRun = false;

            for (var index = 1; index < args.Length; index++)
            {
                switch (args[index].ToLowerInvariant())
                {
                    case "--dry-run":
                        dryRun = true;
                        break;
                    case "--samples" when index + 1 < args.Length && int.TryParse(args[index + 1], out var value):
                        samples = Math.Clamp(value, 1, 12);
                        index++;
                        break;
                    case "--pause" when index + 1 < args.Length && int.TryParse(args[index + 1], out var pause):
                        pauseMs = Math.Clamp(pause, 100, 2000);
                        index++;
                        break;
                    case "--thresholds" when index + 1 < args.Length:
                        var parsed = args[index + 1]
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(item => int.TryParse(item, out var ms) ? Math.Clamp(ms, 200, 6000) : 0)
                            .Where(ms => ms > 0)
                            .ToArray();
                        if (parsed.Length > 0)
                        {
                            thresholds = parsed;
                        }

                        index++;
                        break;
                    case "--corpus" when index + 1 < args.Length:
                        corpusRoot = args[index + 1];
                        index++;
                        break;
                    case "--wav-root" when index + 1 < args.Length:
                        wavRoot = args[index + 1];
                        index++;
                        break;
                }
            }

            return new Options(samples, thresholds, pauseMs, minSeconds, maxSeconds, corpusRoot, wavRoot, dryRun);
        }
    }

    private sealed record Utterance(int Id, string ZhText, string EnText, PcmAudio Audio);

    private sealed record Sample(
        string Name,
        byte[] Pcm,
        double[] SentenceEndsMs,
        int SentenceCount,
        int[] SentenceIds,
        string EnRef)
    {
        public PcmAudio Audio => new(Pcm, TimeSpan.FromMilliseconds(SentenceEndsMs.Length == 0 ? 0 : SentenceEndsMs[^1]));
    }

    private sealed record ObservedEvent(
        string? Name,
        TimeSpan At,
        int? SentenceId,
        bool SentenceBegin,
        bool SentenceEnd,
        string Text,
        string? Error);

    private sealed record AsrUnit(int SentenceId, string Text, TimeSpan? FirstTextAt, TimeSpan? EndAt);

    private sealed record AsrRun(double AudioSeconds, IReadOnlyList<AsrUnit> Units);

    private sealed record UnitMetric(int Id, int Chars, string Text, double? EndMs, int? BoundaryIndex, double? LagMs);

    private sealed record RunMetrics(
        string Sample,
        int Threshold,
        int ReferenceCount,
        int UnitCount,
        double MeanUnitChars,
        int ShortUnits,
        double? FirstTextMs,
        double? FirstEndLeadMs,
        double? MeanLagMs,
        double ChrFSeg,
        double ChrFWhole,
        bool TranslateFailed,
        IReadOnlyList<UnitMetric> Units);

    private sealed record ThresholdSummary(
        int Threshold,
        double UnitRatio,
        double MeanUnitChars,
        double ShortRatio,
        double MeanFirstTextMs,
        double MeanFirstEndLeadMs,
        double MeanLagMs,
        double MeanChrFSeg,
        double MeanChrFWhole,
        int SegWins,
        int Runs);
}
