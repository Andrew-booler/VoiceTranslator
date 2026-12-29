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

/// <summary>段级指标汇总：n、P50/P95、最小值/最大值与单段超 4s 计数；无样本时分位一律为 null。</summary>
public sealed record LatencyMetricSummary(
    int N,
    int? P50Ms,
    int? P95Ms,
    int? MinMs,
    int? MaxMs,
    int Over4s);

/// <summary>阶段耗时汇总：只要 n 与 P50/P95（阶段耗时没有 4s 门槛）。</summary>
public sealed record LatencyStageSummary(int N, int? P50Ms, int? P95Ms);

/// <summary>会话级首音延迟：每会话一个样本（首个真正出声的段）。</summary>
public sealed record TtftaSummary(int N, int? Ms, string? SegmentId);

/// <summary>入样覆盖率：<see cref="Sample"/> 为入样段数，<see cref="Submitted"/> 为提交段数。</summary>
public sealed record LatencySampleCoverage(int Sample, int Submitted);

/// <summary>
/// 达标门槛（D-19-v1）：字段名固定、值随裁定变；<c>CF</c> 门槛待用户拍板，未给时不写该键，
/// 对应判定为 <c>not-adjudicated</c>（不得填 0 或空字符串）。
/// </summary>
public sealed record LatencyThresholdProfile(
    string Id,
    int SlP50Ms,
    int SlP95Ms,
    int TtftaP50Ms,
    int TtftaP95Ms,
    int? CfP50Ms = null,
    int? CfP95Ms = null)
{
    /// <summary>D-19-v1：SL 门槛沿用需求 NFR-02（P50 ≤1.5s、P95 ≤2.5s）；TTFTA 沿用（P50 ≤3.0s、P95 ≤5.0s）。</summary>
    public static LatencyThresholdProfile D19V1 { get; } = new("D-19-v1", 1500, 2500, 3000, 5000);
}

/// <summary>
/// 会话级汇总（JSONL 最后一行 <c>summary</c>）：分位、入样覆盖率、样本充分度三态与达标判定。
/// 三态只有 <c>acceptance</c>/<c>descriptive</c>/<c>insufficient</c>；
/// 判定只有 <c>pass</c>/<c>fail</c>/<c>insufficient-samples</c>/<c>not-adjudicated</c>（不新造第四种）。
/// </summary>
public sealed record LatencySummary(
    int SubmittedSegments,
    int CompletedSegments,
    int DroppedSegments,
    IReadOnlyDictionary<string, int> DropBreakdown,
    IReadOnlyDictionary<string, LatencySampleCoverage> SampleCoverage,
    LatencyMetricSummary SlEst,
    LatencyMetricSummary CommitToFirstFrame,
    LatencyMetricSummary TlEst,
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
/// 全部是纯函数、无 I/O；读写文件由调用方承担。口径变更只改统计层，导出结构不变：
/// <list type="bullet">
/// <item>只写逐段原始打点，派生量（SL/CF/TL/阶段耗时）可按 docs 公式由原始字段重算；</item>
/// <item>门槛值只存在于 <see cref="LatencyThresholdProfile"/>，不写进界面、不散落在代码分支里。</item>
/// </list>
/// </summary>
public static class SessionLatencyExport
{
    public const int SchemaVersion = 1;

    public const string Clock = "session-monotonic";

    public const string ClockOrigin = "capture-start";

    /// <summary>汇总与判定里的指标键；SL/CF/TL/TTFTA 各自独立成列，禁止同表求分位。</summary>
    public const string KeySl = "sl";

    public const string KeyCf = "cf";

    public const string KeyTtl = "ttl";

    public const string KeyTtfta = "ttfta";

    public const string KeyMt = "mt";

    public const string KeyTtsFirstPacket = "ttsFirstPacket";

    public const string KeyPlayStart = "playStart";

    public const string KeyAsrFinalize = "asrFinalize";

    public const string SufficiencyAcceptance = "acceptance";

    public const string SufficiencyDescriptive = "descriptive";

    public const string SufficiencyInsufficient = "insufficient";

    public const string VerdictPass = "pass";

    public const string VerdictFail = "fail";

    public const string VerdictInsufficientSamples = "insufficient-samples";

    public const string VerdictNotAdjudicated = "not-adjudicated";

    /// <summary>谈 P50 的最小样本量（沿用 roadmap §7 的 30 段口径，会话级按会话数同构沿用）。</summary>
    public const int DescriptiveSampleCount = 30;

    /// <summary>可写入「达标」的最小样本量（100 段 / 100 会话）。</summary>
    public const int AcceptanceSampleCount = 100;

    /// <summary>与现有 TSV 同目录、同前缀的文件名，便于配对（FR-702）。</summary>
    public static string FileNameFor(DateTimeOffset startedAt) =>
        $"session-{startedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.latency.jsonl";

    /// <summary>按配置拼出会话元数据（不含密钥；设备名不拼接用户目录）。</summary>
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

    /// <summary>session 记录行（首行）：会话一开始就存在的信息，崩溃后仍能对上号。</summary>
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
            writer.WriteString("ducking", metadata.Config.Ducking);
            writer.WriteStartObject("model");
            writer.WriteString("asr", metadata.Config.AsrModel);
            writer.WriteString("mt", metadata.Config.MtModel);
            writer.WriteString("tts", metadata.Config.TtsModel);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    /// <summary>segment 记录行：原始打点 + 可按公式重算的派生量。</summary>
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
            writer.WriteBoolean("over4s", timing.Over4s);
        });
    }

    /// <summary>
    /// 汇总：分位用最近秩（<see cref="TextMetrics.Percentile"/>，不插值）；入样条件为「Completed 且所需打点非空」。
    /// 不播报模式没有播放打点，<c>sl</c> 的 n=0，此时只报 n 与充分度，不报分位。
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

        var slValues = completed.Where(timing => timing.SlEstMs.HasValue).Select(timing => timing.SlEstMs!.Value).ToList();
        var cfValues = completed
            .Where(timing => timing.CommitToFirstFrameMs.HasValue)
            .Select(timing => timing.CommitToFirstFrameMs!.Value)
            .ToList();
        var tlValues = completed.Where(timing => timing.TlEstMs.HasValue).Select(timing => timing.TlEstMs!.Value).ToList();
        var mtValues = completed.Where(timing => timing.MtMs.HasValue).Select(timing => timing.MtMs!.Value).ToList();
        var ttsValues = completed
            .Where(timing => timing.TtsFirstPacketMs.HasValue)
            .Select(timing => timing.TtsFirstPacketMs!.Value)
            .ToList();
        var playValues = completed
            .Where(timing => timing.PlayStartMs.HasValue)
            .Select(timing => timing.PlayStartMs!.Value)
            .ToList();
        var asrValues = completed
            .Where(timing => timing.AsrFinalizeMs.HasValue)
            .Select(timing => timing.AsrFinalizeMs!.Value)
            .ToList();

        var slEst = SummarizeMetric(slValues, countOver4s: true);
        var cf = SummarizeMetric(cfValues, countOver4s: false);
        var tlEst = SummarizeMetric(tlValues, countOver4s: false);
        var mt = SummarizeStage(mtValues);
        var ttsFirstPacket = SummarizeStage(ttsValues);
        var playStart = SummarizeStage(playValues);
        var asrFinalize = SummarizeStage(asrValues);
        var ttfta = SummarizeTtfta(completed);

        var coverage = new Dictionary<string, LatencySampleCoverage>(StringComparer.Ordinal)
        {
            [KeySl] = new(slEst.N, submittedSegments),
            [KeyCf] = new(cf.N, submittedSegments),
            [KeyTtl] = new(tlEst.N, submittedSegments),
        };

        var sufficiency = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [KeySl] = DescribeSufficiency(slEst.N),
            [KeyCf] = DescribeSufficiency(cf.N),
            [KeyTtl] = DescribeSufficiency(tlEst.N),
            [KeyTtfta] = DescribeSufficiency(ttfta.N),
            [KeyMt] = DescribeSufficiency(mt.N),
            [KeyTtsFirstPacket] = DescribeSufficiency(ttsFirstPacket.N),
            [KeyPlayStart] = DescribeSufficiency(playStart.N),
            [KeyAsrFinalize] = DescribeSufficiency(asrFinalize.N),
        };

        var verdict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [KeySl] = Judge(slEst.N, slEst.P50Ms, slEst.P95Ms, profile.SlP50Ms, profile.SlP95Ms),
            [KeyCf] = Judge(cf.N, cf.P50Ms, cf.P95Ms, profile.CfP50Ms, profile.CfP95Ms),
            [KeyTtl] = Judge(tlEst.N, tlEst.P50Ms, tlEst.P95Ms, null, null),
            [KeyTtfta] = Judge(ttfta.N, ttfta.Ms, ttfta.Ms, profile.TtftaP50Ms, profile.TtftaP95Ms),
            [KeyMt] = Judge(mt.N, mt.P50Ms, mt.P95Ms, null, null),
            [KeyTtsFirstPacket] = Judge(ttsFirstPacket.N, ttsFirstPacket.P50Ms, ttsFirstPacket.P95Ms, null, null),
            [KeyPlayStart] = Judge(playStart.N, playStart.P50Ms, playStart.P95Ms, null, null),
            [KeyAsrFinalize] = Judge(asrFinalize.N, asrFinalize.P50Ms, asrFinalize.P95Ms, null, null),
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
            slEst,
            cf,
            tlEst,
            mt,
            ttsFirstPacket,
            playStart,
            asrFinalize,
            ttfta,
            sufficiency,
            profile,
            verdict);
    }

    /// <summary>summary 记录行（末行）：机器可读的唯一权威数据源。</summary>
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

            writer.WriteStartObject("sampleCoverage");
            foreach (var key in new[] { KeySl, KeyCf, KeyTtl })
            {
                var coverage = summary.SampleCoverage[key];
                writer.WriteStartObject(key);
                writer.WriteNumber("sample", coverage.Sample);
                writer.WriteNumber("submitted", coverage.Submitted);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            WriteMetric(writer, "slEst", summary.SlEst);
            WriteMetric(writer, "commitToFirstFrame", summary.CommitToFirstFrame);
            WriteMetric(writer, "tlEst", summary.TlEst);

            writer.WriteStartObject("stages");
            WriteStage(writer, KeyMt, summary.Mt);
            WriteStage(writer, KeyTtsFirstPacket, summary.TtsFirstPacket);
            WriteStage(writer, KeyPlayStart, summary.PlayStart);
            WriteStage(writer, KeyAsrFinalize, summary.AsrFinalize);
            writer.WriteEndObject();

            writer.WriteStartObject("ttfta");
            writer.WriteNumber("n", summary.Ttfta.N);
            WriteNullableNumber(writer, "ms", summary.Ttfta.Ms);
            WriteNullableString(writer, "segmentId", summary.Ttfta.SegmentId);
            writer.WriteEndObject();

            writer.WriteStartObject("sufficiency");
            foreach (var pair in summary.Sufficiency)
            {
                writer.WriteString(pair.Key, pair.Value);
            }

            writer.WriteEndObject();

            writer.WriteStartObject("thresholdProfile");
            writer.WriteString("id", summary.ThresholdProfile.Id);
            writer.WriteNumber("slP50Ms", summary.ThresholdProfile.SlP50Ms);
            writer.WriteNumber("slP95Ms", summary.ThresholdProfile.SlP95Ms);
            if (summary.ThresholdProfile.CfP50Ms is { } cfP50)
            {
                writer.WriteNumber("cfP50Ms", cfP50);
            }

            if (summary.ThresholdProfile.CfP95Ms is { } cfP95)
            {
                writer.WriteNumber("cfP95Ms", cfP95);
            }

            writer.WriteNumber("ttftaP50Ms", summary.ThresholdProfile.TtftaP50Ms);
            writer.WriteNumber("ttftaP95Ms", summary.ThresholdProfile.TtftaP95Ms);
            writer.WriteEndObject();

            writer.WriteStartObject("verdict");
            foreach (var pair in summary.Verdict)
            {
                writer.WriteString(pair.Key, pair.Value);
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
        // 首个真正出声的段：有首帧送入设备打点的第一段（首段被丢弃时依次后移，契约 §2.1 说明 3）。
        var first = completed.FirstOrDefault(timing => timing.FirstPlaybackFrameSubmittedAtMs.HasValue);
        return first is null
            ? new TtftaSummary(0, null, null)
            : new TtftaSummary(1, first.FirstPlaybackFrameSubmittedAtMs!.Value - first.PcmStartMs, first.SegmentId);
    }

    private static LatencyMetricSummary SummarizeMetric(IReadOnlyList<int> values, bool countOver4s)
    {
        if (values.Count == 0)
        {
            return new LatencyMetricSummary(0, null, null, null, null, 0);
        }

        var sorted = values.OrderBy(value => value).ToArray();
        // 样本不足 30 段不报分位（只报 n 与全部样本值，样本值在逐段记录里）。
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

    private static LatencyStageSummary SummarizeStage(IReadOnlyList<int> values)
    {
        if (values.Count < DescriptiveSampleCount)
        {
            return new LatencyStageSummary(values.Count, null, null);
        }

        var samples = values.Select(value => (double)value).ToArray();
        return new LatencyStageSummary(
            values.Count,
            (int)TextMetrics.Percentile(samples, 50),
            (int)TextMetrics.Percentile(samples, 95));
    }

    private static string DescribeSufficiency(int n) => n switch
    {
        >= AcceptanceSampleCount => SufficiencyAcceptance,
        >= DescriptiveSampleCount => SufficiencyDescriptive,
        _ => SufficiencyInsufficient,
    };

    /// <summary>
    /// 三态判定：样本不足只写 <c>insufficient-samples</c>（不得写成达标或未达标）；
    /// 裁定未给门槛时为 <c>not-adjudicated</c>；否则按 P50 与 P95 双达标判 pass/fail。
    /// </summary>
    private static string Judge(int n, int? p50Ms, int? p95Ms, int? thresholdP50Ms, int? thresholdP95Ms)
    {
        if (n < DescriptiveSampleCount)
        {
            return VerdictInsufficientSamples;
        }

        if (thresholdP50Ms is null || thresholdP95Ms is null || p50Ms is null || p95Ms is null)
        {
            return VerdictNotAdjudicated;
        }

        return p50Ms <= thresholdP50Ms && p95Ms <= thresholdP95Ms ? VerdictPass : VerdictFail;
    }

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

    private static void WriteStage(Utf8JsonWriter writer, string name, LatencyStageSummary stage)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("n", stage.N);
        WriteNullableNumber(writer, "p50", stage.P50Ms);
        WriteNullableNumber(writer, "p95", stage.P95Ms);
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

    private static string DefaultAppVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(SessionLatencyExport).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString()
               ?? "unknown";
    }

    private static string LanguageCode(Language language) => language == Language.En ? "en" : "zh";
}
