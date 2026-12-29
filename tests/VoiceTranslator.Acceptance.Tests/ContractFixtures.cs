using System.Text;
using System.Text.Json.Nodes;
using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// 契约夹具：全部由《迭代一验收取证契约》§4.3/§4.5 手算，不来自任何实现输出。
/// 夹具通过校验脚本只证明「校验器与契约一致」；实现产物必须同样通过。
/// </summary>
internal static class ContractFixtures
{
    public const string Playback = "session-20261229-101500.latency.jsonl";
    public const string NonPlayback = "session-20261229-110000.latency.jsonl";
    public const string Basis = "session-20261229-121500.latency.jsonl";
    /// <summary>C-3 夹具：播报模式、无丢弃，但第 2 段 Completed 缺播放打点（该写的没写）。</summary>
    public const string CoverageDefect = "session-20261229-131500.latency.jsonl";

    public static string Read(string fileName) =>
        File.ReadAllText(RepoPaths.TestData(fileName), Encoding.UTF8);

    public static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        Assert.True(index >= 0, $"夹具缺少预期片段，测试自身已失效：{oldValue}");
        return string.Concat(text.AsSpan(0, index), newValue, text.AsSpan(index + oldValue.Length));
    }

    public static string ReplaceAll(string text, string oldValue, string newValue)
    {
        Assert.Contains(oldValue, text);
        return text.Replace(oldValue, newValue, StringComparison.Ordinal);
    }

    public static JsonObject[] Records(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToArray();

    /// <summary>按真实 TSV 的列序构造同会话记录，用于 F702-7 的同源比对。</summary>
    public static string TsvFromJsonl(string text)
    {
        var records = Records(text);
        var builder = new StringBuilder();
        builder.AppendLine("# VoiceTranslator 会话记录");
        builder.AppendLine("序号\t开始(秒)\t结束(秒)\t状态\t未处理原因\t原文\t译文\t首帧延迟(毫秒)");
        foreach (var segment in records.Where(record => record["type"]!.GetValue<string>() == "segment"))
        {
            var latency = segment["slEstMs"];
            builder
                .Append(segment["segmentId"]!.GetValue<string>()).Append('\t')
                .Append((segment["pcmStartMs"]!.GetValue<int>() / 1000.0).ToString("F3")).Append('\t')
                .Append((segment["pcmEndMs"]!.GetValue<int>() / 1000.0).ToString("F3")).Append('\t')
                .Append(segment["state"]!.GetValue<string>()).Append('\t')
                .Append(segment["dropReason"]?.GetValue<string>() ?? string.Empty).Append('\t')
                .Append(segment["sourceText"]?.GetValue<string>() ?? string.Empty).Append('\t')
                .Append(segment["translatedText"]?.GetValue<string>() ?? string.Empty).Append('\t')
                .Append(latency is null ? string.Empty : latency.GetValue<int>().ToString())
                .AppendLine();
        }

        return builder.ToString();
    }
}
