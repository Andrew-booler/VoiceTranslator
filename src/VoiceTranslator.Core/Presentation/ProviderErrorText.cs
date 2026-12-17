using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 供应商/网络失败的可读文案（FR-507）：把 HTTP 状态、超时、断网、限流等折成中文提示，
/// 不包含密钥；无法识别时保留原始消息，避免吞掉诊断信息。纯函数，便于单测。
/// </summary>
public static class ProviderErrorText
{
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        switch (exception)
        {
            case ProviderException provider:
                return FromText(provider.Message)
                    ?? $"供应商错误：{provider.Message}（可执行 --verify-providers 复检）";

            case HttpRequestException { StatusCode: { } status }:
                return FromStatus((int)status) ?? $"网络请求失败：{exception.Message}";

            case HttpRequestException:
                return "网络不可用或连接中断：请检查网络/代理后重试。";

            case TaskCanceledException or TimeoutException:
                return "请求超时：网络较慢或服务繁忙，请稍后重试。";

            case WebSocketException or SocketException:
                return "网络连接中断：请检查网络/代理后重试。";

            case IOException:
                return "网络读写失败：请检查网络后重试。";

            default:
                return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    /// <summary>段级失败详情映射；无法识别时返回原文，保证仍能看到原因。</summary>
    public static string? DescribeDetail(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? null : FromText(detail) ?? detail;

    private static string? FromStatus(int status) => status switch
    {
        401 or 403 => "鉴权失败：密钥无效或无权限，请检查配置后重试（FR-507）。",
        429 => "供应商限流或额度受限：请稍后重试（FR-507）。",
        >= 500 => "供应商服务异常：请稍后重试（FR-507）。",
        >= 400 => $"请求被拒绝（HTTP {status}）：请检查模型/参数配置（FR-507）。",
        _ => null,
    };

    private static string? FromText(string text)
    {
        if (ContainsAny(text, "HTTP 429", "throttl", "rate limit", "ratelimit", "quota", "额度", "限流"))
        {
            return "供应商限流或额度受限：请稍后重试（FR-507）。";
        }

        if (ContainsAny(text, "HTTP 401", "HTTP 403", "unauthorized", "forbidden", "invalid api", "api key", "鉴权", "密钥"))
        {
            return "鉴权失败：密钥无效或无权限，请检查配置后重试（FR-507）。";
        }

        if (ContainsAny(text, "HTTP 5", "internal server", "service unavailable", "bad gateway", "网关"))
        {
            return "供应商服务异常：请稍后重试（FR-507）。";
        }

        if (ContainsAny(text, "timeout", "timed out", "超时"))
        {
            return "请求超时：网络较慢或服务繁忙，请稍后重试。";
        }

        if (ContainsAny(text, "websocket", "socket", "network", "connect", "dns", "连接", "网络"))
        {
            return "网络不可用或连接中断：请检查网络/代理后重试。";
        }

        return null;
    }

    private static bool ContainsAny(string text, params string[] keywords) =>
        keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
}
