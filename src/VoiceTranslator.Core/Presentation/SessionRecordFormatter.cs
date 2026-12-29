using System.Globalization;
using System.Text;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Presentation;

/// <summary>会话记录的会话级元数据（FR-506）。</summary>
public sealed record SessionRecordMetadata(
    DateTimeOffset StartedAt,
    string InputSource,
    string SourceLanguage,
    string CaptureDevice);

/// <summary>
/// 会话记录（FR-506）：一行一段，含段 id、PCM 起止、状态、未处理原因、原文、译文与段级延迟。
/// 表头与状态/原因都用中文，直接给用户看（Q-08 定稿前字段可能调整）；纯函数，I/O 由调用方承担。
/// </summary>
public static class SessionRecordFormatter
{
    public const string Columns = "序号\t开始(秒)\t结束(秒)\t状态\t未处理原因\t原文\t译文\t首帧延迟(毫秒)";

    public static string ToTsv(SessionRecordMetadata metadata, IReadOnlyList<SegmentSummary> segments)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(segments);

        var builder = new StringBuilder();
        builder.AppendLine("# VoiceTranslator 会话记录");
        builder.AppendLine($"# 开始时间\t{metadata.StartedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"# 音源\t{Escape(metadata.InputSource)}");
        builder.AppendLine($"# 源语言\t{Escape(DescribeLanguage(metadata.SourceLanguage))}");
        builder.AppendLine($"# 采集设备\t{Escape(metadata.CaptureDevice)}");
        builder.AppendLine(Columns);

        foreach (var segment in segments)
        {
            builder
                .Append(Escape(segment.Id)).Append('\t')
                .Append(segment.PcmStart.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)).Append('\t')
                .Append(segment.PcmEnd.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)).Append('\t')
                .Append(DescribeState(segment.State)).Append('\t')
                .Append(segment.DropReason is { } reason ? DescribeDropReason(reason) : string.Empty).Append('\t')
                .Append(Escape(segment.SourceText)).Append('\t')
                .Append(Escape(segment.TranslatedText)).Append('\t')
                .Append(FormatLatency(segment))
                .AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>
    /// 首帧延迟列与 JSONL 的 <c>slEstMs</c> 同一算法（两端各取毫秒整数再相减），
    /// 保证「导出文件能算出的数字 = 报告里的数字」（FR-702）。
    /// </summary>
    private static string FormatLatency(SegmentSummary segment)
    {
        if (segment.Latency is not { } latency)
        {
            return string.Empty;
        }

        var submittedAt = segment.PcmEnd + latency;
        var latencyMs = SegmentTiming.PlaybackLatencyMs(segment.PcmEnd, submittedAt);
        return latencyMs is { } value ? value.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    /// <summary>状态列：Completed/Dropped 用中文，其它中间态保留枚举名（正常记录里不会出现）。</summary>
    private static string DescribeState(SegmentState state) => state switch
    {
        SegmentState.Completed => "完成",
        SegmentState.Dropped => "丢弃",
        _ => state.ToString(),
    };

    /// <summary>未处理原因：给用户看得懂的说法，未映射的保留原值便于诊断。</summary>
    private static string DescribeDropReason(SegmentDropReason reason) => reason switch
    {
        SegmentDropReason.SessionStopped => "会话停止",
        SegmentDropReason.ChannelBacklog => "排队过多",
        SegmentDropReason.PlaybackBacklog => "待播积压",
        SegmentDropReason.StagePaused => "阶段暂停",
        SegmentDropReason.EchoSuppressed => "回声过滤",
        SegmentDropReason.EmptyText => "无有效文本",
        SegmentDropReason.RecognitionFailed => "识别失败",
        SegmentDropReason.TranslationFailed => "翻译失败",
        SegmentDropReason.SynthesisFailed => "合成失败",
        _ => reason.ToString(),
    };

    private static string DescribeLanguage(string language) => language.Trim().ToLowerInvariant() switch
    {
        "zh" => "中文",
        "en" => "英文",
        _ => language,
    };

    /// <summary>把制表符与换行替换为空格，保证一行一段、列数稳定。</summary>
    public static string Escape(string? text) =>
        text is null ? string.Empty : text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
}
