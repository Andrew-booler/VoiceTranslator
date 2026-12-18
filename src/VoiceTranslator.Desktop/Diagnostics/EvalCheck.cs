using System.Diagnostics;
using System.Globalization;
using System.Text;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Eval;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 冻结清单的实机评测（M2 评测入口）：逐条把清单 WAV 送进真实管线
/// （识别 → 翻译 → 合成 → 播放泵），统计中文 CER、英文 WER、SL / TTFTA 的 P50 / P95、
/// 丢弃率与回声抑制命中情况。参考文本取清单的 <c>transcript</c> 列。
///
/// 三条口径决定本入口的数字只能作描述性参考：
/// ① 文件输入没有实时采集，段按「刚采完」提交（<c>PcmEnd</c> = 提交时刻），TTFTA 是折算值；
/// ② 逐条串行提交，一条到终态再提交下一条，SL 不含并发排队，比连续会话偏乐观；
/// ③ 播放端用丢弃式 sink（不出声、不依赖音频设备），SL 终点仍取播放泵首帧写入时刻。
/// 回声抑制默认按配置启用，但条间强制等待「上一条播放结束 + 尾保护带 + 100ms」，否则文件输入的提交时刻
/// 会紧邻上一条播放结束、被策略①判成回声（真实采集由 VAD 尾静音天然拉开），因此本入口只测得到策略②的误抑。
/// </summary>
internal static class EvalCheck
{
    private const string DefaultManifestPath = "artifacts/eval/manifest-2026-12-17.tsv";

    /// <summary>条间额外静默：在回声尾保护带之外再留 100ms，确保策略①不会因贴边命中。</summary>
    private const int EchoGapSafetyMs = 100;

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        var (manifestPath, limit, perLanguage, noEcho) = ParseArguments(args);
        Console.WriteLine("[eval] 冻结清单实机评测：逐条 识别 → 翻译 → 合成 → 播放泵（真实供应商，会计费）");

        if (!File.Exists(manifestPath))
        {
            Console.WriteLine($"[eval] FAIL：清单不存在：{manifestPath}");
            return 1;
        }

        IReadOnlyList<ManifestItem> all;
        try
        {
            all = LoadManifest(manifestPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[eval] FAIL：清单解析失败：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        var items = Select(all, limit, perLanguage);
        if (items.Count == 0)
        {
            Console.WriteLine("[eval] FAIL：筛选后没有条目。");
            return 1;
        }

        var providers = configuration.Providers;
        if (!providers.Asr.HasApiKey || !providers.Mt.HasApiKey || !providers.Tts.HasApiKey)
        {
            Console.WriteLine("[eval] FAIL：三家密钥未齐备，先执行 --verify-config 查看来源。");
            return 1;
        }

        if (!string.Equals(providers.Asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[eval] FAIL：providers.asr.type={providers.Asr.Type}，当前只实现 aliyun。");
            return 1;
        }

        var echoConfiguration = configuration.Audio.Echo;
        var echo = noEcho ? null : echoConfiguration.CreateEchoSuppressor("system");
        var echoGap = TimeSpan.FromMilliseconds(echoConfiguration.WindowTailGuardMs + EchoGapSafetyMs);

        Console.WriteLine($"[eval] 清单：{manifestPath}（共 {all.Count} 条，本次 {items.Count} 条："
                          + $"{Count(items, Language.Zh)} zh / {Count(items, Language.En)} en"
                          + $"{(limit is { } l ? $"，--limit {l}" : string.Empty)}"
                          + $"{(perLanguage is { } p ? $"，--per-lang {p}" : string.Empty)}）");
        Console.WriteLine($"[eval] 回声抑制：{(echo is null ? "已关闭（--no-echo）" : "按配置启用（策略①播放时间窗 + 策略②文本相似度）")}"
                          + (echo is null ? string.Empty : $"；条间等待上一条播放结束 +{echoGap.TotalMilliseconds:F0}ms，"
                              + "排除文件输入「提交时刻紧邻播放结束」的人为重叠，故策略①按设计不会命中")
                          + $"；providers.tts.concurrency={providers.Tts.Concurrency}");
        Console.WriteLine("[eval] 播放端：丢弃式 sink（不出声、不依赖音频设备），SL 终点取播放泵首帧写入时刻");

        await using var recognizer = new AliyunSpeechRecognizer(
            providers.Asr.ApiKey,
            AliyunSpeechRecognizer.DefaultModel,
            ResolveEndpoint(providers.Asr.Endpoint, AliyunSpeechRecognizer.DefaultEndpoint));
        var translator = new AliyunTranslator(providers.Mt.ApiKey, providers.Mt.Type);
        var ownedSynthesizers = new List<AliyunSpeechSynthesizer>();
        var results = new List<EvalSample>();
        var total = Stopwatch.StartNew();

        try
        {
            for (var index = 0; index < providers.Tts.Concurrency; index++)
            {
                ownedSynthesizers.Add(new AliyunSpeechSynthesizer(
                    providers.Tts.ApiKey,
                    providers.Tts.Type,
                    providers.Tts.Voice,
                    providers.Tts.Speed));
            }

            var queue = configuration.Audio.Output.CreatePlaybackQueue();
            await using var scheduler = new SegmentScheduler(
                recognizer,
                translator,
                ownedSynthesizers.Cast<ISpeechSynthesizer>().ToArray(),
                queue,
                echoSuppressor: echo);

            using var pumpStop = new CancellationTokenSource();
            var sink = new DiscardSink();
            var pump = new PlaybackPump(
                queue,
                sink,
                (segmentId, _) => scheduler.NotifySegmentPlaying(segmentId),
                (segmentId, _) => scheduler.NotifySegmentPlayed(segmentId));

            var pumpTask = pump.RunAsync(pumpStop.Token);
            try
            {
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    Console.Write($"[eval] {index + 1}/{items.Count} {item.SampleId}（{LanguageTag(item.Language)}，{item.DurationSeconds:F2}s）… ");

                    PcmAudio audio;
                    try
                    {
                        audio = WavPcmReader.Read(item.WavPath);
                    }
                    catch (Exception ex)
                    {
                        results.Add(new EvalSample(item, Segment: null, Failure: $"{ex.GetType().Name}: {ex.Message}"));
                        Console.WriteLine($"读取失败：{ex.Message}");
                        continue;
                    }

                    // 文件输入没有实时采集：把提交时刻当作「源语音结束」，SL 只含处理与排队延迟。
                    var submittedAt = scheduler.Now;
                    var segment = new Segment(item.SampleId, item.Language, submittedAt - audio.Duration, submittedAt);
                    scheduler.Submit(segment, audio.Pcm);
                    await scheduler.WaitForIdleAsync();

                    results.Add(new EvalSample(item, segment, Failure: null));
                    Console.WriteLine(Describe(item, segment));

                    if (echo is not null)
                    {
                        await WaitForEchoGapAsync(scheduler, segment, echoGap);
                    }
                }
            }
            finally
            {
                pumpStop.Cancel();
                await pumpTask;
            }

            total.Stop();
            var resultsPath = WriteResults(results, manifestPath);
            Report(results, scheduler, recognizer, pump, sink, echo is not null, echoGap, total.Elapsed);
            Console.WriteLine($"[eval] 结果明细：{resultsPath}（artifacts/ 不入库）");
            return results.Count == items.Count ? 0 : 1;
        }
        finally
        {
            foreach (var synthesizer in ownedSynthesizers)
            {
                await synthesizer.DisposeAsync();
            }
        }
    }

    private static void Report(
        IReadOnlyList<EvalSample> results,
        SegmentScheduler scheduler,
        AliyunSpeechRecognizer recognizer,
        PlaybackPump pump,
        DiscardSink sink,
        bool echoEnabled,
        TimeSpan echoGap,
        TimeSpan elapsed)
    {
        Console.WriteLine();
        Console.WriteLine($"[eval] 用时 {elapsed.TotalMinutes:F1} 分钟；ASR 连接次数 {recognizer.ConnectionCount}（段间复用成立时应为 1，D-16/Q-11）；"
                          + $"播放泵写入 {pump.FramesWritten} 帧，sink 接收 {sink.BytesWritten} 字节");

        var failed = results
            .Where(result => result.Segment is not { State: SegmentState.Completed })
            .ToList();

        foreach (var language in new[] { Language.Zh, Language.En })
        {
            var group = results.Where(result => result.Item.Language == language).ToList();
            if (group.Count == 0)
            {
                continue;
            }

            ReportAccuracy(group);
            ReportLatency(group);
        }

        Console.WriteLine();
        Console.WriteLine($"[eval] 总计：提交 {results.Count} 条，Completed {results.Count - failed.Count}，"
                          + $"未完成 {failed.Count}（丢弃率 {Percent(failed.Count, results.Count)}）");

        var byReason = failed
            .GroupBy(result => result.Segment?.DropReason?.ToString() ?? "读取失败")
            .OrderByDescending(g => g.Count());
        foreach (var reason in byReason)
        {
            Console.WriteLine($"[eval]   {reason.Key}：{reason.Count()} 条");
        }

        if (failed.Count > 0)
        {
            Console.WriteLine("[eval] 失败条目（逐条原因）：");
            foreach (var result in failed)
            {
                var detail = result.Failure
                             ?? (result.Segment is { } segment
                                 ? $"{segment.DropReason}：{segment.DropDetail ?? "无说明"}"
                                 : "未知");
                var text = result.Segment?.SourceText is { } source ? $"；识别文本「{Truncate(source, 40)}」" : "；无识别文本";
                Console.WriteLine($"[eval]   {result.Item.SampleId}（{LanguageTag(result.Item.Language)}）：{detail}{text}");
            }
        }

        Console.WriteLine();
        if (echoEnabled)
        {
            var suppressed = results.Count(result => result.Segment?.DropReason == SegmentDropReason.EchoSuppressed);
            var byStrategy = scheduler.EchoSuppressedByStrategy;
            Console.WriteLine($"[eval] 回声抑制：命中 {suppressed} / {results.Count} 段（误抑率 {Percent(suppressed, results.Count)}）"
                              + (byStrategy.Count == 0
                                  ? string.Empty
                                  : "（" + string.Join("；", byStrategy.Select(pair => $"{pair.Key}={pair.Value}")) + "）"));
            Console.WriteLine($"[eval]   方法：条间等待上一条播放结束 +{echoGap.TotalMilliseconds:F0}ms 再提交下一条，"
                              + "因此策略①（播放时间窗）不会命中；该数字只反映策略②（文本相似度）对不同句子的误判，"
                              + "不代表真实会话里「边播边说」的重叠场景。");
        }
        else
        {
            Console.WriteLine("[eval] 回声抑制：已关闭（--no-echo），未统计回声误抑率；条文与译文可全量计入准确率。");
        }

        ReportWorst(results);

        Console.WriteLine();
        Console.WriteLine("[eval] 口径与局限（描述性数字，不构成验收结论）：");
        Console.WriteLine("[eval]   · 样本量：本次为清单子集、单次运行、单一网络环境；语料无噪声/口语/远场，准确率偏乐观；");
        Console.WriteLine("[eval]   · 提交方式：逐条串行（一条到终态再提交下一条），段间无并发争用与排队积压，SL 偏乐观；");
        Console.WriteLine("[eval]   · 时间口径：文件输入无实时采集，PcmEnd 取提交时刻；TTFTA = 音频时长 + SL（折算值，非会话级实测）；");
        Console.WriteLine("[eval]   · 判定方式：CER/WER 为自动指标，未逐条人工判定；按 docs/roadmap.md §7 的门槛，"
                          + "延迟 ≥30 段方可谈 P50、≥100 段才可写入验收，P95 尤其不足；");
        Console.WriteLine("[eval]   · 失败/未识别条目不进入准确率分母，因此准确率只覆盖「识别出文本」的样本。");
    }

    private static void ReportAccuracy(IReadOnlyList<EvalSample> group)
    {
        var language = group[0].Item.Language;
        var metric = language == Language.Zh ? "CER" : "WER";
        var unit = language == Language.Zh ? "字" : "词";

        var scored = group
            .Where(result => result.Segment is { } segment && Segment.HasTranslatableText(segment.SourceText))
            .Select(result => (Result: result, Score: Measure(result.Item, result.Segment!.SourceText)))
            .ToList();
        var unmeasured = group.Count - scored.Count;

        var totalEdits = scored.Sum(pair => (long)pair.Score.Edits);
        var totalUnits = scored.Sum(pair => (long)pair.Score.ReferenceUnits);
        var aggregate = totalUnits == 0 ? 0 : totalEdits * 100.0 / totalUnits;
        var mean = scored.Count == 0 ? 0 : scored.Average(pair => pair.Score.Rate) * 100;

        Console.WriteLine();
        Console.WriteLine($"[eval] {LanguageTag(language)}：清单 {group.Count} 条；识别出文本 {scored.Count}，空识别/未识别 {unmeasured}");
        Console.WriteLine($"[eval]   {metric} 聚合 {aggregate:F2}%（编辑 {totalEdits} / 参考 {totalUnits}{unit}）；"
                          + $"逐条均值 {mean:F2}%（n={scored.Count}）");
    }

    private static void ReportLatency(IReadOnlyList<EvalSample> group)
    {
        var language = LanguageTag(group[0].Item.Language);
        var completed = group
            .Where(result => result.Segment is { State: SegmentState.Completed, Latency: not null })
            .Select(result => result.Segment!)
            .ToList();

        if (completed.Count == 0)
        {
            Console.WriteLine($"[eval]   SL / TTFTA：无 Completed 段，无法统计");
            return;
        }

        var sl = completed.Select(segment => segment.Latency!.Value.TotalMilliseconds).ToList();
        var ttfta = completed
            .Where(segment => segment.FirstPlaybackFrameSubmittedAt is not null)
            .Select(segment => (segment.FirstPlaybackFrameSubmittedAt!.Value - segment.PcmStart).TotalMilliseconds)
            .ToList();

        Console.WriteLine($"[eval]   SL P50 {TextMetrics.Percentile(sl, 50):F0}ms / P95 {TextMetrics.Percentile(sl, 95):F0}ms（n={sl.Count}，仅 Completed 段）");
        if (ttfta.Count > 0)
        {
            Console.WriteLine($"[eval]   TTFTA 折算 P50 {TextMetrics.Percentile(ttfta, 50) / 1000:F2}s / "
                              + $"P95 {TextMetrics.Percentile(ttfta, 95) / 1000:F2}s（n={ttfta.Count}；音频时长 + SL，含首条建连）");
        }

        if (completed.Count < 100)
        {
            Console.WriteLine($"[eval]   {language} 延迟样本 {completed.Count} 段，未达「≥100 段才可写入验收」的门槛，仅作描述");
        }
    }

    private static void ReportWorst(IReadOnlyList<EvalSample> results)
    {
        var scored = results
            .Where(result => result.Segment is { } segment && Segment.HasTranslatableText(segment.SourceText))
            .Select(result => (Result: result, Score: Measure(result.Item, result.Segment!.SourceText)))
            .Where(pair => pair.Score.HasReference)
            .OrderByDescending(pair => pair.Score.Rate)
            .Take(5)
            .ToList();

        if (scored.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine("[eval] 偏差最大的 5 条（供人工抽检，未逐条核对）：");
        foreach (var (result, score) in scored)
        {
            Console.WriteLine($"[eval]   {result.Item.SampleId} 错误率 {score.Rate * 100:F1}%（{score.Edits}/{score.ReferenceUnits}）");
            Console.WriteLine($"[eval]     参考「{Truncate(result.Item.Transcript, 60)}」");
            Console.WriteLine($"[eval]     识别「{Truncate(result.Segment!.SourceText, 60)}」");
        }
    }

    private static string WriteResults(
        IReadOnlyList<EvalSample> results,
        string manifestPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath)) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"results-{DateTime.Now:yyyyMMdd-HHmmss}.tsv");

        var builder = new StringBuilder();
        builder.AppendLine("sample_id\tcorpus\tlang\tduration_s\tstate\tdrop_reason\tmetric\tref_units\tedits\terror_rate\tsl_ms\tttfta_ms\tsource_text\ttranslated_text\treference");
        foreach (var result in results)
        {
            var segment = result.Segment;
            var score = segment is { } s && Segment.HasTranslatableText(s.SourceText)
                ? Measure(result.Item, s.SourceText)
                : default;
            var state = segment?.State.ToString() ?? "LoadFailed";
            var dropReason = result.Failure ?? segment?.DropReason?.ToString() ?? string.Empty;
            var metric = result.Item.Language == Language.Zh ? "CER" : "WER";
            var sl = segment?.Latency is { } latency ? latency.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture) : string.Empty;
            var ttfta = segment?.FirstPlaybackFrameSubmittedAt is { } first
                ? (first - segment.PcmStart).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)
                : string.Empty;

            builder.Append(string.Join('\t', new[]
            {
                Cell(result.Item.SampleId),
                Cell(result.Item.Corpus),
                Cell(LanguageTag(result.Item.Language)),
                result.Item.DurationSeconds.ToString("F3", CultureInfo.InvariantCulture),
                Cell(state),
                Cell(dropReason),
                metric,
                score.ReferenceUnits.ToString(CultureInfo.InvariantCulture),
                score.Edits.ToString(CultureInfo.InvariantCulture),
                score.HasReference ? score.Rate.ToString("F4", CultureInfo.InvariantCulture) : string.Empty,
                sl,
                ttfta,
                Cell(segment?.SourceText),
                Cell(segment?.TranslatedText),
                Cell(result.Item.Transcript),
            }));
            builder.AppendLine();
        }

        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private static TextErrorCount Measure(ManifestItem item, string? hypothesis) =>
        item.Language == Language.Zh
            ? TextMetrics.Cer(item.Transcript, hypothesis)
            : TextMetrics.Wer(item.Transcript, hypothesis);

    private static string Describe(ManifestItem item, Segment segment)
    {
        var state = segment.DropReason is { } reason
            ? $"{segment.State}（{reason}：{segment.DropDetail ?? "无说明"}）"
            : segment.State.ToString();

        var accuracy = string.Empty;
        if (Segment.HasTranslatableText(segment.SourceText))
        {
            var score = Measure(item, segment.SourceText);
            var metric = item.Language == Language.Zh ? "CER" : "WER";
            accuracy = $"，{metric} {score.Rate * 100:F1}%";
        }
        else
        {
            accuracy = "，无识别文本";
        }

        var latency = segment.Latency is { } value ? $"SL {value.TotalMilliseconds:F0}ms" : "无 SL";
        return $"{state}{accuracy}，{latency}";
    }

    private static async Task WaitForEchoGapAsync(SegmentScheduler scheduler, Segment segment, TimeSpan gap)
    {
        if (segment.FirstPlaybackFrameSubmittedAt is null || segment.EndedAt is not { } endedAt)
        {
            return;
        }

        var remaining = endedAt + gap - scheduler.Now;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining);
        }
    }

    private static IReadOnlyList<ManifestItem> LoadManifest(string manifestPath)
    {
        var lines = File.ReadAllLines(manifestPath);
        Dictionary<string, int>? columns = null;
        var items = new List<ManifestItem>();

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            var cells = line.Split('\t');
            if (columns is null)
            {
                columns = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var column = 0; column < cells.Length; column++)
                {
                    columns[cells[column]] = column;
                }

                foreach (var required in new[] { "sample_id", "corpus", "lang", "wav_rel_path", "duration_s", "transcript" })
                {
                    if (!columns.ContainsKey(required))
                    {
                        throw new InvalidDataException($"表头缺少列 {required}（第 {index + 1} 行）。");
                    }
                }

                continue;
            }

            if (cells.Length <= columns.Values.Max())
            {
                throw new InvalidDataException($"第 {index + 1} 行列数不足（{cells.Length}）。");
            }

            string Read(string name) => cells[columns[name]].Trim();

            var language = Read("lang").ToLowerInvariant() switch
            {
                "zh" => Language.Zh,
                "en" => Language.En,
                var other => throw new InvalidDataException($"第 {index + 1} 行 lang={other}，只支持 zh/en。"),
            };

            if (!double.TryParse(Read("duration_s"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
            {
                throw new InvalidDataException($"第 {index + 1} 行 duration_s 不是数字。");
            }

            items.Add(new ManifestItem(
                Line: index + 1,
                SampleId: Read("sample_id"),
                Corpus: Read("corpus"),
                Language: language,
                WavPath: Path.GetFullPath(Read("wav_rel_path"), Environment.CurrentDirectory),
                Transcript: Read("transcript"),
                DurationSeconds: duration));
        }

        if (columns is null)
        {
            throw new InvalidDataException("清单没有表头（sample_id 起的那一行）。");
        }

        return items;
    }

    private static IReadOnlyList<ManifestItem> Select(
        IReadOnlyList<ManifestItem> items,
        int? limit,
        int? perLanguage)
    {
        IEnumerable<ManifestItem> selected = items;
        if (perLanguage is { } count)
        {
            var taken = new Dictionary<Language, int>();
            selected = selected.Where(item =>
            {
                taken.TryGetValue(item.Language, out var current);
                if (current >= count)
                {
                    return false;
                }

                taken[item.Language] = current + 1;
                return true;
            });
        }

        if (limit is { } total)
        {
            selected = selected.Take(total);
        }

        return selected.ToList();
    }

    private static int Count(IReadOnlyList<ManifestItem> items, Language language) =>
        items.Count(item => item.Language == language);

    private static (string ManifestPath, int? Limit, int? PerLanguage, bool NoEcho) ParseArguments(string[] args)
    {
        var manifestPath = Path.GetFullPath(DefaultManifestPath, Environment.CurrentDirectory);
        int? limit = null;
        int? perLanguage = null;
        var noEcho = false;

        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index].ToLowerInvariant())
            {
                case "--limit" when index + 1 < args.Length && int.TryParse(args[index + 1], out var count):
                    limit = Math.Max(1, count);
                    index++;
                    break;
                case "--per-lang" when index + 1 < args.Length && int.TryParse(args[index + 1], out var per):
                    perLanguage = Math.Max(1, per);
                    index++;
                    break;
                case "--no-echo":
                    noEcho = true;
                    break;
                default:
                    manifestPath = Path.GetFullPath(args[index], Environment.CurrentDirectory);
                    break;
            }
        }

        return (manifestPath, limit, perLanguage, noEcho);
    }

    private static Uri ResolveEndpoint(string endpoint, Uri fallback) =>
        string.IsNullOrWhiteSpace(endpoint) ? fallback : new Uri(endpoint);

    private static string LanguageTag(Language language) => language == Language.Zh ? "zh" : "en";

    private static string Percent(int part, int total) =>
        total == 0 ? "0.0%" : $"{part * 100.0 / total:F1}%";

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "（空）" : text.Length <= max ? text : text[..max] + "…";

    private static string Cell(string? value) =>
        (value ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>清单的一行；<c>transcript</c> 列即参考文本（已按语料规则归一）。</summary>
    private sealed record ManifestItem(
        int Line,
        string SampleId,
        string Corpus,
        Language Language,
        string WavPath,
        string Transcript,
        double DurationSeconds);

    /// <summary>一条样本的执行结果；WAV 读取失败时 <see cref="Segment"/> 为 null，原因在 <see cref="Failure"/>。</summary>
    private sealed record EvalSample(ManifestItem Item, Segment? Segment, string? Failure);

    /// <summary>丢弃式播放端：保留播放泵与排队的真实节奏，但不发声、不依赖音频设备。</summary>
    private sealed class DiscardSink : IPlaybackSink
    {
        private long _bytesWritten;

        public long BytesWritten => Interlocked.Read(ref _bytesWritten);

        public void Write(ReadOnlySpan<byte> pcm) => Interlocked.Add(ref _bytesWritten, pcm.Length);
    }
}
