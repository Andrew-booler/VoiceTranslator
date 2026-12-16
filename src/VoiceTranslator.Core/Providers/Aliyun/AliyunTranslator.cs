using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>
/// 阿里云百炼 qwen-mt-flash（D-10）。按段整段翻译，整段译文即 FR-303 的「首包」（D-11）。
/// 输出约束见 docs/模型与供应商.md §3.3：只接受纯译文。
/// </summary>
public sealed class AliyunTranslator : ITranslator
{
    public const string DefaultModel = "qwen-mt-flash";

    public static Uri DefaultEndpoint { get; } = new("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions");

    /// <summary>共享连接池；超时统一由调用方的取消令牌控制（§6 的单段超时）。</summary>
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly string _model;

    public AliyunTranslator(string apiKey, string model = DefaultModel, Uri? endpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _endpoint = endpoint ?? DefaultEndpoint;
        _apiKey = apiKey;
        _model = model;
    }

    public async Task<string> TranslateAsync(
        string sourceText,
        Language sourceLanguage,
        Language targetLanguage,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceText);
        if (sourceLanguage == targetLanguage)
        {
            throw new ArgumentException("源语言与目标语言相同：MVP 只支持中↔英（D-04）。", nameof(targetLanguage));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    model = _model,
                    messages = new object[]
                    {
                        new { role = "user", content = BuildPrompt(sourceText, targetLanguage) },
                    },
                    temperature = 0.1,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderException("MT", $"HTTP {(int)response.StatusCode}：{Truncate(body)}");
        }

        using var document = JsonDocument.Parse(body);
        return Validate(ReadContent(document.RootElement));
    }

    private static string BuildPrompt(string sourceText, Language targetLanguage) =>
        targetLanguage == Language.En
            ? $"Translate the following text into English. Output the translation only, without explanation, prefixes or quotes:\n{sourceText}"
            : $"把下面的文本翻译成中文。只输出译文，不要解释、前缀或引号：\n{sourceText}";

    private static string ReadContent(JsonElement root)
    {
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content)
            && content.GetString() is { } text)
        {
            return text;
        }

        throw new ProviderException("MT", "响应缺少 choices[0].message.content。");
    }

    /// <summary>§3.3 的失败判定：空串、仅标点、带「翻译：/译文：」前缀都不得进入 TTS 与字幕。</summary>
    private static string Validate(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.Any(char.IsLetterOrDigit))
        {
            throw new ProviderException("MT", "返回内容为空或仅标点。");
        }

        if (trimmed.StartsWith("翻译：", StringComparison.Ordinal) || trimmed.StartsWith("译文：", StringComparison.Ordinal))
        {
            throw new ProviderException("MT", "返回内容带「翻译：/译文：」前缀。");
        }

        return trimmed;
    }

    private static string Truncate(string body) => body.Length <= 200 ? body : body[..200] + "…";
}
