using System.Text.RegularExpressions;

namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 日志脱敏（NFR-08）：日志、错误提示与诊断输出都不得出现密钥本身或其首尾片段。
/// 生产路径本身就不把密钥传给日志；这里再兜一层，挡住异常文本里可能夹带的鉴权头或查询串。
/// </summary>
public sealed class LogRedactor
{
    public const string Replacement = "***";

    private static readonly Regex BearerPattern = new(
        @"(?<prefix>\bBearer)\s+[A-Za-z0-9._~+/=-]{4,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex KeyValuePattern = new(
        @"(?<key>\b(?:api[-_]?key|authorization|access[-_]?token|x-api-key)\b\s*[:=]\s*[""']?)"
        + @"[A-Za-z0-9._~+/=-]{4,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string[] _secrets;

    public LogRedactor(IEnumerable<string>? secrets)
    {
        _secrets = (secrets ?? Array.Empty<string>())
            .Where(secret => !string.IsNullOrWhiteSpace(secret))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(secret => secret.Length)
            .ToArray();
    }

    /// <summary>配置里已知的密钥原值一律替换为 <see cref="Replacement"/>；再处理鉴权头/查询串形态。</summary>
    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;
        foreach (var secret in _secrets)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, Replacement, StringComparison.Ordinal);
            }
        }

        result = BearerPattern.Replace(result, match => match.Groups["prefix"].Value + " " + Replacement);
        result = KeyValuePattern.Replace(result, match => match.Groups["key"].Value + Replacement);
        return result;
    }
}
