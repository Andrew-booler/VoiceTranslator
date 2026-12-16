using System.Net.Http;
using System.Net.WebSockets;
using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 验证各能力端点的可达性：ASR（阿里百炼 / 腾讯云）、翻译与 TTS（阿里云百炼）。
/// 未配置密钥时只能证明 DNS/TLS/HTTP 链路可达与鉴权拒绝，不能证明模型可用。
/// </summary>
internal static class ProviderConnectivityCheck
{
    private static readonly (string Stage, string Url)[] HttpsTargets =
    {
        ("ASR-百炼", "https://dashscope.aliyuncs.com/api-ws/v1/inference"),
        ("ASR-腾讯", "https://asr.cloud.tencent.com/"),
        ("MT-百炼", "https://dashscope.aliyuncs.com/compatible-mode/v1/models"),
        ("TTS-百炼", "https://dashscope.aliyuncs.com/api-ws/v1/inference"),
    };

    private static readonly (string Stage, string Url)[] WebSocketTargets =
    {
        ("ASR-百炼", "wss://dashscope.aliyuncs.com/api-ws/v1/inference"),
    };

    public static async Task<int> RunAsync(AppConfiguration configuration)
    {
        Console.WriteLine("[providers] 开始验证供应商端点可达性…");
        PrintKeyPresence(configuration);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        var allReachable = true;

        foreach (var (stage, url) in HttpsTargets)
        {
            allReachable &= await ProbeHttpsAsync(http, stage, url);
        }

        foreach (var (stage, url) in WebSocketTargets)
        {
            allReachable &= await ProbeWebSocketAsync(stage, url);
        }

        Console.WriteLine("[providers] 说明：以上只验证端点级连通性，未做鉴权调用与模型质量验证；");
        Console.WriteLine("           通过 --verify-config 确认密钥已配置后，才能在 M1 做真实请求。");
        Console.WriteLine($"[providers] 结果：{(allReachable ? "PASS（端点均可达）" : "FAIL（存在不可达端点）")}");
        return allReachable ? 0 : 1;
    }

    private static void PrintKeyPresence(AppConfiguration configuration)
    {
        var providers = configuration.Providers;
        PrintKeyState("providers.asr.apiKey", providers.Asr.ApiKeySource, ConfigurationLoader.AsrApiKeyVariable);
        PrintKeyState("providers.mt.apiKey ", providers.Mt.ApiKeySource, ConfigurationLoader.MtApiKeyVariable);
        PrintKeyState("providers.tts.apiKey", providers.Tts.ApiKeySource, ConfigurationLoader.TtsApiKeyVariable);
    }

    private static void PrintKeyState(string key, ApiKeySource source, string variable)
    {
        var state = source == ApiKeySource.NotConfigured
            ? $"未配置（环境变量 {variable} 与用户配置均为空）"
            : $"已配置（来源：{source.ToDisplayName()}）";

        Console.WriteLine($"[providers] {key}：{state}");
    }

    private static async Task<bool> ProbeHttpsAsync(HttpClient http, string stage, string url)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            Console.WriteLine($"[providers] {stage,-8} HTTPS {(int)response.StatusCode,-3} {url}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[providers] {stage,-8} HTTPS 不可达 {url} -> {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> ProbeWebSocketAsync(string stage, string url)
    {
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        try
        {
            await socket.ConnectAsync(new Uri(url), timeout.Token);
            Console.WriteLine($"[providers] {stage,-8} WSS 握手成功（未发送鉴权头） {url}");
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "probe", CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            var message = ex.Message;

            if (message.Contains("401", StringComparison.Ordinal) || message.Contains("403", StringComparison.Ordinal))
            {
                Console.WriteLine($"[providers] {stage,-8} WSS 端点可达，鉴权拒绝（未配置密钥，符合预期） {url}");
                return true;
            }

            if (message.Contains("404", StringComparison.Ordinal))
            {
                Console.WriteLine($"[providers] {stage,-8} WSS 端点可达，但路径返回 404（协议路径可能已变更） {url}");
                return true;
            }

            Console.WriteLine($"[providers] {stage,-8} WSS 不可达 {url} -> {ex.GetType().Name}: {message}");
            return false;
        }
    }
}
