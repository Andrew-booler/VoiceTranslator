using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Eval;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Presentation;

/// <summary>影响延迟的关键配置（跨会话比较前先确认同配置，FR-702）。</summary>
public sealed record LatencyExportConfig(
    bool Speak,
    int MaxSentenceSilenceMs,
    int MaxUtteranceSeconds,
    int TtsConcurrency,
    bool EchoSuppression,
    string Ducking,
    string AsrModel,
    string MtModel,
    string TtsModel);

/// <summary>JSONL 第 1 行 <c>session</c> 记录的元数据（FR-702）。</summary>
public sealed record LatencyExportMetadata(
    string SessionId,
    DateTimeOffset StartedAt,
    string InputSource,
    string CaptureDevice,
    string SourceLanguage,
    string TargetLanguage,
    LatencyExportConfig Config,
    string AppVersion,
    string OperatingSystem,
    string Architecture);

/// <summary>段级指标汇总：n、P50/P95、最小值/最大值与单段超 4s 计数；无样本时分位与测量值为 null。</summary>
public sealed record LatencyMetricSummary(
    int N,
    int? P50Ms,
    int? P95Ms,
    int? MinMs,
    int? MaxMs,
    int Over4s);

/// <summary>阶段耗时汇总：n/P50/P95/最小值/最大值（阶段类指标本期无门槛，也没有 4s 计数）。</summary>
public sealed record LatencyStageSummary(int N, int? P50Ms, int? P95Ms, int? MinMs, int? MaxMs);

/// <summary>会话级首音延迟：每会话一个样本（首个真正出声的段）。</summary>
public sealed record TtftaSummary(int N, int? Ms, string? SegmentId);

/// <summary>
/// 入样覆盖率：<see cref="Sample"/> 为入样段数，<see cref="Submitted"/> 恒为 <c>submittedSegments</c>（E-4），
/// <see cref="Ratio"/> 在提交段为 0 时为 null（E-6）。
/// </summary>
public sealed record LatencySampleCoverage(int Sample, int Submitted, double? Ratio);

/// <summary>单个指标的门槛（毫秒整数）。</summary>
public sealed record LatencyThreshold(int P50Ms, int P95Ms);

/// <summary>
/// 达标门槛（D-19-v1）：字段与指标键固定、值随裁定变。没有门槛的指标在 <c>metrics</c> 里写 <c>null</c>，
/// 对应判定恒为 <c>not-adjudicated</c>（E-3）。
/// </summary>
public sealed record LatencyThresholdProfile(
    string Id,
    IReadOnlyDictionary<string, LatencyThreshold?> Metrics)
{
    /// <summary>D-19-v1：SL 沿用 NFR-02（P50 ≤1.5s、P95 ≤2.5s）；TTFTA 沿用（P50 ≤3.0s、P95 ≤5.0s）；其余本期无门槛。</summary>
    public static LatencyThresholdProfile D19V1 { get; } = new(
        "D-19-v1",
        new Dictionary<string, LatencyThreshold?>(StringComparer.Ordinal)
        {
            [SessionLatencyExport.KeySl] = new LatencyThreshold(1500, 2500),
            [SessionLatencyExport.KeyCf] = null,
            [SessionLatencyExport.KeyTl] = null,
            [SessionLatencyExport.KeyTtfta] = new LatencyThreshold(3000, 5000),
            [SessionLatencyExport.KeyMt] = null,
            [SessionLatencyExport.KeyTtsFirstPacket] = null,
            [SessionLatencyExport.KeyPlayStart] = null,
            [SessionLatencyExport.KeyAsrFinalize] = null,
        });

    /// <summary>该指标的门槛；键缺失或值为 null 表示本期不判定。</summary>
    public LatencyThreshold? ThresholdFor(string key) =>
        Metrics.TryGetValue(key, out var threshold) ? threshold : null;
}

/// <summary>
/// 会话级汇总（JSONL 最后一行 <c>summary</c>）：8 个规范指标键的分位、入样覆盖率、样本充分度三态与达标判定。
/// 三态只有 <c>acceptance</c>/<c>descriptive</c>/<c>insufficient</c>；
/// 判定只有 <c>pass</c>/<c>fail</c>/<c>insufficient-samples</c>/<c>not-adjudicated</c>（不新造第四种）。
/// </summary>
public sealed record LatencySummary(
    int SubmittedSegments,
    int CompletedSegments,
    int DroppedSegments,
    IReadOnlyDictionary<string, int> DropBreakdown,
    IReadOnlyDictionary<string, LatencySampleCoverage> SampleCoverage,
    LatencyMetricSummary Sl,
    LatencyMetricSummary Cf,
    LatencyMetricSummary Tl,
    LatencyStageSummary Mt,
    LatencyStageSummary TtsFirstPacket,
    LatencyStageSummary PlayStart,
    LatencyStageSummary AsrFinalize,
    TtftaSummary Ttfta,
    IReadOnlyDictionary<string, string> Sufficiency,
    LatencyThresholdProfile ThresholdProfile,
    IReadOnlyDictionary<string, string> Verdict);

/// <summary>
/// 按段阶段耗时的取证导出（FR-702）：把段打点投影成 JSONL 的三类记录（session / segment / summary）。
/// 全部是纯函数、无 I/O；读写文件由调用方承担（NFR-07：实时路径不写盘）。
/// <para>
/// 写入时机按契约 §10.10 E-11 冻结为「会话停止时整份写」：崩溃、强杀、断电、异常退出的会话没有本文件，
/// 取证时不得强杀进程，也不得用其它会话的文件替代。
/// </para>
/// <list type="bullet">
/// <item>只写逐段原始打点，9 个派生量（SL/CF/TL/阶段耗时/over4s）按公式由原始字段重算（E-2）；</item>
/// <item>门槛值只存在于 <see cref="LatencyThresholdProfile"/>，不写进界面、不散落在代码分支里。</item>
/// </list>
/// </summary>
public static class SessionLatencyExport
{
    public const int SchemaVersion = 1;

    public const string Clock = "session-monotonic";

    public const string ClockOrigin = "capture-start";

    /// <summary>规范指标键（8 个，E-10）：SL/CF/TL/TTFTA 各自独立成列，禁止同表求分位。</summary>
    public const string KeySl = "sl";

    public const string KeyCf = "cf";

    public const string KeyTl = "tl";

    public const string KeyTtfta = "ttfta";

    public const string KeyMt = "mt";

    public const string KeyTtsFirstPacket = "ttsFirstPacket";

    public const string KeyPlayStart = "playStart";

    public const string KeyAsrFinalize = "asrFinalize";

    /// <summary>7 个段级指标键（<c>sampleCoverage</c> 覆盖它们，会话级的 <c>ttfta</c> 不入内，E-10 第 2 条）。</summary>
    public static readonly IReadOnlyList<string> SegmentMetricKeys = new[]
    {
        KeySl,
        KeyCf,
        KeyTl,
        KeyMt,
        KeyTtsFirstPacket,
        KeyPlayStart,
        KeyAsrFinalize,
    };

    /// <summary>8 个规范指标键的固定顺序（sufficiency/verdict/thresholdProfile/metrics 共用）。</summary>
    public static readonly IReadOnlyList<string> MetricKeys = new[]
    {
        KeySl,
        KeyCf,
        KeyTl,
        KeyTtfta,
        KeyMt,
        KeyTtsFirstPacket,
        KeyPlayStart,
        KeyAsrFinalize,
    };

    public const string SufficiencyAcceptance = "acceptance";

    public const string SufficiencyDescriptive = "descriptive";

    public const string SufficiencyInsufficient = "insufficient";

    public const string VerdictPass = "pass";

    public const string VerdictFail = "fail";

    public const string VerdictInsufficientSamples = "insufficient-samples";

    public const string VerdictNotAdjudicated = "not-adjudicated";

    /// <summary>谈 P50 的最小样本量（段级沿用 roadmap §7 的 30 段口径）。</summary>
    public const int DescriptiveSampleCount = 30;

    /// <summary>可写入「达标」的最小样本量（段级 100 段；会话级 100 会话）。</summary>
    public const int AcceptanceSampleCount = 100;

    /// <summary>
    /// 会话文件名主干（E-1 R-1）：<c>sessionId</c> 去掉最后一个连字符及其后的纯数字进程号。
    /// 例：<c>session-20261229-140355-12345</c> → <c>session-20261229-140355</c>；TSV 与 JSONL 共用该主干。
    /// </summary>
    public static string SessionFileStem(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var index = sessionId.LastIndexOf('-');
        var suffix = index >= 0 && index < sessionId.Length - 1 ? sessionId[(index + 1)..] : string.Empty;
        if (index <= 0 || suffix.Length == 0 || !suffix.All(char.IsAsciiDigit))
        {
            throw new ArgumentException($"sessionId 必须以「-<进程号>」结尾：{sessionId}", nameof(sessionId));
        }

        return sessionId[..index];
    }

    /// <summary>与 TSV 同主干、可直接配对的 JSONL 文件名（E-1 R-4：导出时文件名不变）。</summary>
    public static string FileNameFor(string sessionId) => SessionFileStem(sessionId) + ".latency.jsonl";

    /// <summary>与 JSONL 同主干的 TSV 文件名（配对规则见 E-1 R-2）。</summary>
    public static string TsvFileNameFor(string sessionId) => SessionFileStem(sessionId) + ".tsv";

    /// <summary>按配置拼出会话元数据（不含密钥；设备名不拼接用户目录；ducking 用校验回退后的生效值，E-5）。</summary>
    public static LatencyExportMetadata CreateMetadata(
        AppConfiguration configuration,
        string sessionId,
        DateTimeOffset startedAt,
        string inputSource,
        string captureDevice,
        string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var providers = configuration.Providers;
        var source = configuration.Ui.SourceLanguage;
        return new LatencyExportMetadata(
            sessionId,
            startedAt,
            inputSource,
            captureDevice,
            LanguageCode(source),
            LanguageCode(source == Language.Zh ? Language.En : Language.Zh),
            new LatencyExportConfig(
                configuration.Audio.Output.Speak,
                providers.Asr.MaxSentenceSilence,
                providers.Asr.MaxUtteranceSeconds,
                providers.Tts.Concurrency,
                configuration.Audio.Echo.Enabled,
                configuration.Audio.Output.Ducking,
                providers.Asr.Type,
                providers.Mt.Type,
                providers.Tts.Type),
            string.IsNullOrWhiteSpace(appVersion) ? DefaultAppVersion() : appVersion,
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString());
    }

    /// <summary>把段投影成导出记录：只保留终态段，按 <c>segmentId</c> 单调递增（便于 diff 与人工抽查）。</summary>
    public static IReadOnlyList<SegmentTiming> ProjectSegments(IReadOnlyList<Segment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return segments
            .Where(segment => Segment.IsTerminal(segment.State))
            .OrderBy(segment => segment.Id, StringComparer.Ordinal)
            .Select(SegmentTiming.FromSegment)
            .ToArray();
    }

    /// <summary>session 记录行（首行）：会话级元数据，用于跨会话比较前先确认同配置。</summary>
    public static string BuildSessionLine(LatencyExportMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return WriteLine(writer =>
        {
            writer.WriteString("type", "session");
            writer.WriteNumber("schema", SchemaVersion);
            writer.WriteString("sessionId", metadata.SessionId);
            writer.WriteString(
                "startedAt",
                metadata.StartedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
            writer.WriteString("clock", Clock);
            writer.WriteString("clockOrigin", ClockOrigin);
            writer.WriteStartObject("app");
            writer.WriteString("version", metadata.AppVersion);
            writer.WriteString("os", metadata.OperatingSystem);
            writer.WriteString("arch", metadata.Architecture);
            writer.WriteEndObject();
            writer.WriteString("inputSource", metadata.InputSource);
            writer.WriteString("captureDevice", metadata.CaptureDevice);
            writer.WriteStartObject("language");
            writer.WriteString("source", metadata.SourceLanguage);
            writer.WriteString("target", metadata.TargetLanguage);
            writer.WriteEndObject();
            writer.WriteStartObject("config");
            writer.WriteBoolean("speak", metadata.Config.Speak);
            writer.WriteNumber("maxSentenceSilenceMs", metadata.Config.MaxSentenceSilenceMs);
            writer.WriteNumber("maxUtteranceSeconds", metadata.Config.MaxUtteranceSeconds);
            writer.WriteNumber("ttsConcurrency", metadata.Config.TtsConcurrency);
            writer.WriteBoolean("echoSuppression", metadata.Config.EchoSuppression);
            writer.WriteString("ducking", NormalizeDucking(metadata.Config.Ducking));
            writer.WriteStartObject("model");
            writer.WriteString("asr", metadata.Config.AsrModel);
            writer.WriteString("mt", metadata.Config.MtModel);
            writer.WriteString("tts", metadata.Config.TtsModel);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    /// <summary>segment 记录行：原始打点 + 9 个必出派生键（值可为 null，不省略键，E-2）。</summary>
    public static string BuildSegmentLine(string sessionId, SegmentTiming timing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(timing);

        return WriteLine(writer =>
        {
            writer.WriteString("type", "segment");
            writer.WriteString("sessionId", sessionId);
            writer.WriteString("segmentId", timing.SegmentId);
            writer.WriteString("state", timing.State);
            WriteNullableString(writer, "dropReason", timing.DropReason?.ToString());
            WriteNullableString(writer, "dropDetail", timing.DropDetail);
            writer.WriteBoolean("forcedTruncation", timing.ForcedTruncation);
            writer.WriteNumber("pcmStartMs", timing.PcmStartMs);
            writer.WriteNumber("pcmEndMs", timing.PcmEndMs);
            writer.WriteString("pcmEndBasis", timing.PcmEndBasis);
            WriteNullableNumber(writer, "commitTriggeredAtMs", timing.CommitTriggeredAtMs);
            WriteNullableNumber(writer, "recognitionStartedAtMs", timing.RecognitionStartedAtMs);
            WriteNullableNumber(writer, "recognitionCompletedAtMs", timing.RecognitionCompletedAtMs);
            WriteNullableNumber(writer, "translationStartedAtMs", timing.TranslationStartedAtMs);
            WriteNullableNumber(writer, "translationCompletedAtMs", timing.TranslationCompletedAtMs);
            WriteNullableNumber(writer, "synthesisStartedAtMs", timing.SynthesisStartedAtMs);
            WriteNullableNumber(writer, "synthesisFirstFrameAtMs", timing.SynthesisFirstFrameAtMs);
            WriteNullableNumber(writer, "firstPlaybackFrameSubmittedAtMs", timing.FirstPlaybackFrameSubmittedAtMs);
            WriteNullableNumber(writer, "endedAtMs", timing.EndedAtMs);
            WriteNullableString(writer, "sourceText", timing.SourceText);
            WriteNullableString(writer, "translatedText", timing.TranslatedText);
            WriteNullableString(writer, "echoStrategy", timing.EchoStrategy);
            writer.WriteNumber("durationMs", timing.DurationMs);
            WriteNullableNumber(writer, "slEstMs", timing.SlEstMs);
            WriteNullableNumber(writer, "commitToFirstFrameMs", timing.CommitToFirstFrameMs);
            WriteNullableNumber(writer, "tlEstMs", timing.TlEstMs);
            WriteNullableNumber(writer, "asrFinalizeMs", timing.AsrFinalizeMs);
            WriteNullableNumber(writer, "mtMs", timing.MtMs);
            WriteNullableNumber(writer, "ttsFirstPacketMs", timing.TtsFirstPacketMs);
            WriteNullableNumber(writer, "playStartMs", timing.PlayStartMs);
            WriteNullableNumber(writer, "totalMs", timing.TotalMs);
            WriteNullableBoolean(writer, "over4s", timing.Over4s);
        });
    }

    /// <summary>
    /// 汇总：分位用最近秩（<see cref="TextMetrics.Percentile"/>，不插值）；入样条件为「Completed 且所需打点非空」。
    /// 样本不足 30 段不报分位（只报 n 与 min/max，逐段样本值在 segment 行里）；不播报模式 <c>sl</c> 的 n=0。
    /// </summary>
    public static LatencySummary Summarize(
        IReadOnlyList<SegmentTiming> timings,
        int submittedSegments,
        LatencyThresholdProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(timings);
        profile ??= LatencyThresholdProfile.D19V1;

        var completed = timings.Where(timing => timing.State == SegmentTiming.StateCompleted).ToList();
        var dropped = timings.Where(timing => timing.State == SegmentTiming.StateDropped).ToList();

        var sl = SummarizeMetric(completed, timing => timing.SlEstMs, countOver4s: true);
        var cf = SummarizeMetric(completed, timing => timing.CommitToFirstFrameMs, countOver4s: false);
        var tl = SummarizeMetric(completed, timing => timing.TlEstMs, countOver4s: false);
        var mt = SummarizeStage(completed, timing => timing.MtMs);
        var ttsFirstPacket = SummarizeStage(completed, timing => timing.TtsFirstPacketMs);
        var playStart = SummarizeStage(completed, timing => timing.PlayStartMs);
        var asrFinalize = SummarizeStage(completed, timing => timing.AsrFinalizeMs);
        var ttfta = SummarizeTtfta(completed);

        var metricSamples = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [KeySl] = sl.N,
            [KeyCf] = cf.N,
            [KeyTl] = tl.N,
            [KeyMt] = mt.N,
            [KeyTtsFirstPacket] = ttsFirstPacket.N,
            [KeyPlayStart] = playStart.N,
            [KeyAsrFinalize] = asrFinalize.N,
        };

        var coverage = new Dictionary<string, LatencySampleCoverage>(StringComparer.Ordinal);
        foreach (var key in SegmentMetricKeys)
        {
            var sample = metricSamples[key];
            coverage[key] = new LatencySampleCoverage(
                sample,
                submittedSegments,
                submittedSegments == 0 ? null : Math.Round((double)sample / submittedSegments, 4));
        }

        var sampleCounts = new Dictionary<string, int>(metricSamples, StringComparer.Ordinal)
        {
            [KeyTtfta] = ttfta.N,
        };

        var sufficiency = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in MetricKeys)
        {
            sufficiency[key] = DescribeSufficiency(sampleCounts[key]);
        }

        var verdict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // 会话级指标按会话数判定（30/100 会话），段级按段数判定（30/100 段），不得互相套用。
            [KeySl] = Judge(KeySl, sl.N, sl.P50Ms, sl.P95Ms, profile, sessionLevel: false),
            [KeyCf] = Judge(KeyCf, cf.N, cf.P50Ms, cf.P95Ms, profile, sessionLevel: false),
            [KeyTl] = Judge(KeyTl, tl.N, tl.P50Ms, tl.P95Ms, profile, sessionLevel: false),
            [KeyTtfta] = JudgeTtfta(ttfta, profile),
            [KeyMt] = Judge(KeyMt, mt.N, mt.P50Ms, mt.P95Ms, profile, sessionLevel: false),
            [KeyTtsFirstPacket] = Judge(KeyTtsFirstPacket, ttsFirstPacket.N, ttsFirstPacket.P50Ms, ttsFirstPacket.P95Ms, profile, sessionLevel: false),
            [KeyPlayStart] = Judge(KeyPlayStart, playStart.N, playStart.P50Ms, playStart.P95Ms, profile, sessionLevel: false),
            [KeyAsrFinalize] = Judge(KeyAsrFinalize, asrFinalize.N, asrFinalize.P50Ms, asrFinalize.P95Ms, profile, sessionLevel: false),
        };

        var dropBreakdown = dropped
            .Where(timing => timing.DropReason.HasValue)
            .GroupBy(timing => timing.DropReason!.Value.ToString(), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return new LatencySummary(
            submittedSegments,
            completed.Count,
            dropped.Count,
            dropBreakdown,
            coverage,
            sl,
            cf,
            tl,
            mt,
            ttsFirstPacket,
            playStart,
            asrFinalize,
            ttfta,
            sufficiency,
            profile,
            verdict);
    }

    /// <summary>summary 记录行（末行）：机器可读的唯一权威数据源（结构见契约 §10.10 E-10）。</summary>
    public static string BuildSummaryLine(LatencySummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return WriteLine(writer =>
        {
            writer.WriteString("type", "summary");
            writer.WriteNumber("submittedSegments", summary.SubmittedSegments);
            writer.WriteNumber("completedSegments", summary.CompletedSegments);
            writer.WriteNumber("droppedSegments", summary.DroppedSegments);

            writer.WriteStartObject("dropBreakdown");
            foreach (var pair in summary.DropBreakdown)
            {
                writer.WriteNumber(pair.Key, pair.Value);
            }

            writer.WriteEndObject();

            writer.WriteStartObject("metrics");
            WriteMetric(writer, KeySl, summary.Sl);
            WriteMetric(writer, KeyCf, summary.Cf);
            WriteMetric(writer, KeyTl, summary.Tl);
            WriteTtfta(writer, summary.Ttfta);
            WriteStage(writer, KeyMt, summary.Mt);
            WriteStage(writer, KeyTtsFirstPacket, summary.TtsFirstPacket);
            WriteStage(writer, KeyPlayStart, summary.PlayStart);
            WriteStage(writer, KeyAsrFinalize, summary.AsrFinalize);
            writer.WriteEndObject();

            writer.WriteStartObject("sampleCoverage");
            foreach (var key in SegmentMetricKeys)
            {
                var coverage = summary.SampleCoverage[key];
                writer.WriteStartObject(key);
                writer.WriteNumber("sample", coverage.Sample);
                writer.WriteNumber("submitted", coverage.Submitted);
                if (coverage.Ratio is { } ratio)
                {
                    writer.WriteNumber("ratio", ratio);
                }
                else
                {
                    writer.WriteNull("ratio");
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            writer.WriteStartObject("sufficiency");
            foreach (var key in MetricKeys)
            {
                writer.WriteString(key, summary.Sufficiency[key]);
            }

            writer.WriteEndObject();

            writer.WriteStartObject("thresholdProfile");
            writer.WriteString("id", summary.ThresholdProfile.Id);
            writer.WriteStartObject("metrics");
            foreach (var key in MetricKeys)
            {
                if (summary.ThresholdProfile.ThresholdFor(key) is { } threshold)
                {
                    writer.WriteStartObject(key);
                    writer.WriteNumber("p50ms", threshold.P50Ms);
                    writer.WriteNumber("p95ms", threshold.P95Ms);
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNull(key);
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartObject("verdict");
            foreach (var key in MetricKeys)
            {
                writer.WriteString(key, summary.Verdict[key]);
            }

            writer.WriteEndObject();
        });
    }

    /// <summary>整份 JSONL：session → 按 segmentId 递增的 segment → summary，UTF-8 无 BOM、LF 换行。</summary>
    public static string BuildJsonl(
        LatencyExportMetadata metadata,
        IReadOnlyList<Segment> segments,
        int submittedSegments,
        LatencyThresholdProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(segments);

        var timings = ProjectSegments(segments);
        var builder = new StringBuilder();
        builder.Append(BuildSessionLine(metadata)).Append('\n');
        foreach (var timing in timings)
        {
            builder.Append(BuildSegmentLine(metadata.SessionId, timing)).Append('\n');
        }

        builder.Append(BuildSummaryLine(Summarize(timings, submittedSegments, profile))).Append('\n');
        return builder.ToString();
    }

    private static TtftaSummary SummarizeTtfta(IReadOnlyList<SegmentTiming> completed)
    {
        // 首个真正出声的段：有首帧送入设备打点的第一段（首段被丢弃时依次后移）。
        var first = completed.FirstOrDefault(timing => timing.FirstPlaybackFrameSubmittedAtMs.HasValue);
        return first is null
            ? new TtftaSummary(0, null, null)
            : new TtftaSummary(1, first.FirstPlaybackFrameSubmittedAtMs!.Value - first.PcmStartMs, first.SegmentId);
    }

    private static LatencyMetricSummary SummarizeMetric(
        IReadOnlyList<SegmentTiming> completed,
        Func<SegmentTiming, int?> selector,
        bool countOver4s)
    {
        var values = completed
            .Select(selector)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToList();

        if (values.Count == 0)
        {
            return new LatencyMetricSummary(0, null, null, null, null, 0);
        }

        var sorted = values.OrderBy(value => value).ToArray();
        // 样本不足 30 段不报分位（只报 n 与 min/max，全部样本值在逐段记录里）。
        var percentiles = values.Count < DescriptiveSampleCount
            ? (P50: (int?)null, P95: (int?)null)
            : (P50: (int?)TextMetrics.Percentile(values.Select(value => (double)value).ToArray(), 50),
                P95: (int?)TextMetrics.Percentile(values.Select(value => (double)value).ToArray(), 95));
        return new LatencyMetricSummary(
            values.Count,
            percentiles.P50,
            percentiles.P95,
            sorted[0],
            sorted[^1],
            countOver4s ? values.Count(value => value > 4000) : 0);
    }

    private static LatencyStageSummary SummarizeStage(
        IReadOnlyList<SegmentTiming> completed,
        Func<SegmentTiming, int?> selector)
    {
        var values = completed
            .Select(selector)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToList();

        if (values.Count == 0)
        {
            return new LatencyStageSummary(0, null, null, null, null);
        }

        var sorted = values.OrderBy(value => value).ToArray();
        if (values.Count < DescriptiveSampleCount)
        {
            return new LatencyStageSummary(values.Count, null, null, sorted[0], sorted[^1]);
        }

        var samples = values.Select(value => (double)value).ToArray();
        return new LatencyStageSummary(
            values.Count,
            (int)TextMetrics.Percentile(samples, 50),
            (int)TextMetrics.Percentile(samples, 95),
            sorted[0],
            sorted[^1]);
    }

    private static string DescribeSufficiency(int n) => n switch
    {
        >= AcceptanceSampleCount => SufficiencyAcceptance,
        >= DescriptiveSampleCount => SufficiencyDescriptive,
        _ => SufficiencyInsufficient,
    };

    /// <summary>
    /// 判定顺序（E-3，先命中先返回）：① 无门槛 → <c>not-adjudicated</c>（无论 n）；
    /// ② 有门槛但样本不足 → <c>insufficient-samples</c>；③ 达标比较 → <c>pass</c>/<c>fail</c>。
    /// </summary>
    private static string Judge(
        string key,
        int n,
        int? p50Ms,
        int? p95Ms,
        LatencyThresholdProfile profile,
        bool sessionLevel)
    {
        if (profile.ThresholdFor(key) is not { } threshold)
        {
            return VerdictNotAdjudicated;
        }

        var minimum = sessionLevel ? AcceptanceSampleCount : DescriptiveSampleCount;
        if (n < minimum || p50Ms is null || p95Ms is null)
        {
            return VerdictInsufficientSamples;
        }

        return p50Ms <= threshold.P50Ms && p95Ms <= threshold.P95Ms ? VerdictPass : VerdictFail;
    }

    /// <summary>会话级 TTFTA：每会话 1 个样本，只有累计 ≥100 会话才可能 pass/fail（单文件恒 insufficient）。</summary>
    private static string JudgeTtfta(TtftaSummary ttfta, LatencyThresholdProfile profile)
    {
        if (profile.ThresholdFor(KeyTtfta) is not { } threshold)
        {
            return VerdictNotAdjudicated;
        }

        if (ttfta.N < AcceptanceSampleCount || ttfta.Ms is not { } ms)
        {
            return VerdictInsufficientSamples;
        }

        return ms <= threshold.P50Ms && ms <= threshold.P95Ms ? VerdictPass : VerdictFail;
    }

    /// <summary>段的派生键必须全部出现（E-2）：段级 over4s 是 bool?，缺失写 null。</summary>
    private static void WriteMetric(Utf8JsonWriter writer, string name, LatencyMetricSummary metric)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("n", metric.N);
        WriteNullableNumber(writer, "p50ms", metric.P50Ms);
        WriteNullableNumber(writer, "p95ms", metric.P95Ms);
        WriteNullableNumber(writer, "minMs", metric.MinMs);
        WriteNullableNumber(writer, "maxMs", metric.MaxMs);
        writer.WriteNumber("over4s", metric.Over4s);
        writer.WriteEndObject();
    }

    private static void WriteTtfta(Utf8JsonWriter writer, TtftaSummary ttfta)
    {
        writer.WriteStartObject(KeyTtfta);
        writer.WriteNumber("n", ttfta.N);
        WriteNullableNumber(writer, "ms", ttfta.Ms);
        WriteNullableString(writer, "segmentId", ttfta.SegmentId);
        writer.WriteEndObject();
    }

    private static void WriteStage(Utf8JsonWriter writer, string name, LatencyStageSummary stage)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("n", stage.N);
        WriteNullableNumber(writer, "p50ms", stage.P50Ms);
        WriteNullableNumber(writer, "p95ms", stage.P95Ms);
        WriteNullableNumber(writer, "minMs", stage.MinMs);
        WriteNullableNumber(writer, "maxMs", stage.MaxMs);
        writer.WriteEndObject();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteNullableBoolean(Utf8JsonWriter writer, string name, bool? value)
    {
        if (value is { } flag)
        {
            writer.WriteBoolean(name, flag);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>一行一个 JSON 对象：字段顺序由调用方固定，不缩进（便于 diff 与逐行解析）。</summary>
    private static string WriteLine(Action<Utf8JsonWriter> writeFields)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
               {
                   Indented = false,
                   // 中文与「+08:00」原样写出：JSON 合法且便于人工抽查；控制字符仍按 JSON 规则转义。
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            writeFields(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>E-5：ducking 只允许 off/duck/mute，导出的是校验回退后的生效值。</summary>
    private static string NormalizeDucking(string? ducking) => ducking?.Trim().ToLowerInvariant() switch
    {
        "duck" => "duck",
        "mute" => "mute",
        _ => "off",
    };

    private static string DefaultAppVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(SessionLatencyExport).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString()
               ?? "unknown";
    }

    private static string LanguageCode(Language language) => language == Language.En ? "en" : "zh";
}
