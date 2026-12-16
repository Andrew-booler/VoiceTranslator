using System.Text.Json;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>百炼流式事件的头部字段：事件名与错误摘要（错误信息不含密钥，可直接进日志）。</summary>
internal readonly record struct AliyunEvent(string? Name, string Error)
{
    public static AliyunEvent From(JsonElement root)
    {
        if (!root.TryGetProperty("header", out var header))
        {
            return new AliyunEvent(null, string.Empty);
        }

        var name = header.TryGetProperty("event", out var eventElement) ? eventElement.GetString() : null;
        var code = header.TryGetProperty("error_code", out var codeElement) ? codeElement.GetString() : null;
        var message = header.TryGetProperty("error_message", out var messageElement) ? messageElement.GetString() : null;

        var error = code is null && message is null ? string.Empty : $"{code}: {message}";
        return new AliyunEvent(name, error);
    }
}
