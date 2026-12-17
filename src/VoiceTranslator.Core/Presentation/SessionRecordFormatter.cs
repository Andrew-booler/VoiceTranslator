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
/// 会话记录的最小 TSV 格式（FR-506）：一行一段，含段 id、PCM 起止、状态、丢弃原因、原文、译文与段级 SL。
/// Q-08（记录格式）尚未定稿，本格式是 M3 的可读实现，字段与分隔符可能随 Q-08 调整；纯函数，I/O 由调用方承担。
/// </summary>
public static class SessionRecordFormatter
{
    public const string Columns = "段ID\tPCM起(s)\tPCM止(s)\t状态\t丢弃原因\t原文\t译文\tSL(ms)";

    public static string ToTsv(SessionRecordMetadata metadata, IReadOnlyList<SegmentSummary> segments)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(segments);

        var builder = new StringBuilder();
        builder.AppendLine("# VoiceTranslator 会话记录（M3 最小格式，Q-08 未定稿，字段可能调整）");
        builder.AppendLine($"# 开始时间\t{metadata.StartedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"# 音源\t{Escape(metadata.InputSource)}");
        builder.AppendLine($"# 源语言\t{Escape(metadata.SourceLanguage)}");
        builder.AppendLine($"# 采集设备\t{Escape(metadata.CaptureDevice)}");
        builder.AppendLine(Columns);

        foreach (var segment in segments)
        {
            builder
                .Append(Escape(segment.Id)).Append('\t')
                .Append(segment.PcmStart.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)).Append('\t')
                .Append(segment.PcmEnd.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)).Append('\t')
                .Append(segment.State).Append('\t')
                .Append(segment.DropReason is { } reason ? reason.ToString() : string.Empty).Append('\t')
                .Append(Escape(segment.SourceText)).Append('\t')
                .Append(Escape(segment.TranslatedText)).Append('\t')
                .Append(segment.Latency is { } latency
                    ? latency.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)
                    : string.Empty)
                .AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>把制表符与换行替换为空格，保证一行一段、列数稳定。</summary>
    public static string Escape(string? text) =>
        text is null ? string.Empty : text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
}
