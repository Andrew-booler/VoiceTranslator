using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 探针级真实鉴权验证：只用最短请求确认「模型真的可用」，并记录首包/总耗时与用量。
/// 不涉及 M1 的采集管线、VAD 切句与播放；任何输出都不回显密钥（NFR-08）。
/// </summary>
internal static class LiveProbe
{
    private const string MtEndpoint = "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions";
    private const string TtsEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";
    private const string AsrEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";

    private const string ProbeSentence = "今天天气很好，我们下午去公园散步吧。";
    private const string TtsText = "今天天气很好。";

    /// <summary>配置里的 TTS 模型名来自设计文档快照；当前官方文档的实时合成模型为 qwen-audio-3.x-tts-flash。</summary>
    private const string FallbackTtsModel = "qwen-audio-3.1-tts-flash";
    private const string FallbackTtsVoice = "longanhuan_v3.1";

    private const string SampleAudioUrl = "https://g-adoc.alcasset.com/media/maas_docs/sfm-cn/zh/audios/6a4b3c2d1e0f9093.wav";

    /// <summary>识别送音频节奏：16kHz/单声道/16bit，一帧 3200 字节 = 100ms，按 1:1 实时速率送入。</summary>
    private const int AsrFrameBytes = 3200;
    private const int AsrFrameIntervalMs = 100;
    private const int AsrBytesPerMillisecond = 32;

    /// <summary>finish-task 前的静音收尾，模拟 VAD 判定句尾后的静音。</summary>
    private const int AsrSilenceMs = 300;

    public static async Task<int> RunAsync(AppConfiguration configuration)
    {
        Console.WriteLine("[live] 开始探针级鉴权验证（不启动 UI、不采集麦克风）…");
        PrintKeySources(configuration);

        var mt = await ProbeTranslationAsync(configuration.Providers.Mt);
        Console.WriteLine();

        var (ttsOk, pcm) = await ProbeSynthesisAsync(configuration.Providers.Tts);
        Console.WriteLine();

        if (pcm.Length == 0)
        {
            pcm = await TryLoadSampleAudioAsync();
        }

        var asrOk = pcm is { Length: > 0 } && await ProbeRecognitionAsync(configuration.Providers.Asr, pcm);
        Console.WriteLine();

        var allOk = mt && ttsOk && asrOk;
        Console.WriteLine($"[live] 结果：{(allOk ? "PASS（三家均完成真实鉴权调用）" : "FAIL（存在未通过项，见上）")}");
        return allOk ? 0 : 1;
    }

    private static void PrintKeySources(AppConfiguration configuration)
    {
        var providers = configuration.Providers;
        Console.WriteLine($"[live] providers.asr.apiKey：{Describe(providers.Asr.ApiKeySource)}");
        Console.WriteLine($"[live] providers.mt.apiKey ：{Describe(providers.Mt.ApiKeySource)}");
        Console.WriteLine($"[live] providers.tts.apiKey：{Describe(providers.Tts.ApiKeySource)}");
    }

    private static string Describe(ApiKeySource source) =>
        source == ApiKeySource.NotConfigured ? "未配置（跳过该项）" : $"已配置（来源：{source.ToDisplayName()}）";

    private static async Task<bool> ProbeTranslationAsync(MtConfiguration mt)
    {
        Console.WriteLine($"[live] 翻译：model={mt.Type}，源文本 {ProbeSentence.Length} 字");

        if (!mt.HasApiKey)
        {
            Console.WriteLine("[live] 翻译：SKIP（未配置密钥）");
            return false;
        }

        var request = new
        {
            model = mt.Type,
            messages = new object[]
            {
                new { role = "user", content = $"Translate the following text into English. Output the translation only, without explanation or quotes:\n{ProbeSentence}" },
            },
            temperature = 0.1,
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mt.ApiKey);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
            using var message = new HttpRequestMessage(HttpMethod.Post, MtEndpoint) { Content = content };
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
            var headersMs = stopwatch.ElapsedMilliseconds;
            var body = await response.Content.ReadAsStringAsync();
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"[live] 翻译：FAIL HTTP {(int)response.StatusCode}（响应头 {headersMs}ms）{ExtractMessage(body)}");
                return false;
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var text = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim();
            var usage = root.TryGetProperty("usage", out var usageElement) ? usageElement : default;

            Console.WriteLine($"[live] 翻译：PASS 首包 {headersMs}ms，总耗时 {stopwatch.ElapsedMilliseconds}ms");
            Console.WriteLine($"[live] 翻译：译文「{text}」");
            if (usage.ValueKind == JsonValueKind.Object)
            {
                Console.WriteLine($"[live] 翻译用量：prompt_tokens={Read(usage, "prompt_tokens")}，completion_tokens={Read(usage, "completion_tokens")}，total_tokens={Read(usage, "total_tokens")}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[live] 翻译：FAIL {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static async Task<(bool Ok, byte[] Pcm)> ProbeSynthesisAsync(TtsConfiguration tts)
    {
        Console.WriteLine($"[live] 合成：config type={tts.Type}，voice={(string.IsNullOrWhiteSpace(tts.Voice) ? "（未配置）" : tts.Voice)}，文本「{TtsText}」");

        if (!tts.HasApiKey)
        {
            Console.WriteLine("[live] 合成：SKIP（未配置密钥）");
            return (false, []);
        }

        // 配置里的模型名来自设计文档快照；当前官方文档的模型为 qwen-audio-3.x-tts-flash，
        // 因此先按配置试一次，失败再按当前文档的模型/音色回退一次，并明确标注实际使用的是哪一个。
        var candidates = new List<(string Model, string Voice)>
        {
            (tts.Type, string.IsNullOrWhiteSpace(tts.Voice) ? FallbackTtsVoice : tts.Voice),
        };

        if (!tts.Type.StartsWith("qwen-audio", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add((FallbackTtsModel, FallbackTtsVoice));
        }

        if (!candidates.Exists(candidate => candidate.Model == "qwen3-tts-flash"))
        {
            candidates.Add(("qwen3-tts-flash", string.IsNullOrWhiteSpace(tts.Voice) ? FallbackTtsVoice : tts.Voice));
        }

        foreach (var (model, voice) in candidates)
        {
            var (ok, pcm) = await SynthesizeOnceAsync(tts, model, voice);
            if (ok)
            {
                return (true, pcm);
            }

            Console.WriteLine($"[live] 合成：model={model} 失败，{(candidates.Count > 1 ? "继续尝试下一个候选" : "无其他候选")}");
        }

        return (false, []);
    }

    private static async Task<(bool Ok, byte[] Pcm)> SynthesizeOnceAsync(TtsConfiguration tts, string model, string voice)
    {
        Console.WriteLine($"[live] 合成：尝试 model={model}，voice={voice}");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {tts.ApiKey}");

        var taskId = Guid.NewGuid().ToString("N");
        var audio = new MemoryStream();
        var stopwatch = Stopwatch.StartNew();
        long firstAudioMs = -1;

        try
        {
            await socket.ConnectAsync(new Uri(TtsEndpoint), timeout.Token);
            await SendJsonAsync(socket, new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "tts",
                    function = "SpeechSynthesizer",
                    model,
                    parameters = new
                    {
                        text_type = "PlainText",
                        voice,
                        format = "pcm",
                        sample_rate = 16000,
                        volume = 50,
                        rate = 1,
                        pitch = 1,
                        enable_ssml = false,
                    },
                    input = new { },
                },
            }, timeout.Token);

            while (!timeout.IsCancellationRequested)
            {
                var (kind, payload) = await ReceiveAsync(socket, timeout.Token);

                if (kind == WebSocketMessageType.Binary)
                {
                    firstAudioMs = firstAudioMs < 0 ? stopwatch.ElapsedMilliseconds : firstAudioMs;
                    audio.Write(payload);
                    continue;
                }

                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                var @event = root.GetProperty("header").TryGetProperty("event", out var eventElement) ? eventElement.GetString() : null;

                switch (@event)
                {
                    case "task-started":
                        await SendJsonAsync(socket, new
                        {
                            header = new { action = "continue-task", task_id = taskId, streaming = "duplex" },
                            payload = new { input = new { text = TtsText } },
                        }, timeout.Token);
                        await SendJsonAsync(socket, new
                        {
                            header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                            payload = new { input = new { } },
                        }, timeout.Token);
                        break;

                    case "task-failed":
                        Console.WriteLine($"[live] 合成：FAIL {ExtractError(root)}（model={model}）");
                        return (false, []);

                    case "task-finished":
                        stopwatch.Stop();
                        Console.WriteLine($"[live] 合成：PASS model={model}，首包音频 {firstAudioMs}ms，总耗时 {stopwatch.ElapsedMilliseconds}ms，音频 {audio.Length} 字节（16kHz/单声道/16bit → 约 {audio.Length / 32000.0:F2}s）");
                        return (true, audio.ToArray());
                }
            }

            Console.WriteLine("[live] 合成：FAIL 超时未收到 task-finished");
            return (false, []);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[live] 合成：FAIL {ex.GetType().Name}: {ex.Message}");
            return (false, []);
        }
    }

    private static async Task<bool> ProbeRecognitionAsync(AsrConfiguration asr, byte[] pcm)
    {
        var model = ResolveAsrModel(asr.Type);
        Console.WriteLine($"[live] 识别：config type={asr.Type} → model={model}，音频 {pcm.Length} 字节（{pcm.Length / 32000.0:F2}s）");

        if (!asr.HasApiKey)
        {
            Console.WriteLine("[live] 识别：SKIP（未配置密钥）");
            return false;
        }

        if (model is "tencent" or "stub")
        {
            Console.WriteLine($"[live] 识别：SKIP（探针只实现 aliyun/Fun-ASR 协议，type={asr.Type} 的适配器尚未实现）");
            return false;
        }

        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint) ? AsrEndpoint : asr.Endpoint;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {asr.ApiKey}");

        var taskId = Guid.NewGuid().ToString("N");
        var recognizedText = string.Empty;
        var sentenceEvents = 0;
        var sentenceSamples = new List<string>();
        var lastSentenceRaw = string.Empty;
        double duration = 0;
        var stopwatch = Stopwatch.StartNew();
        long connectMs = -1;
        long finishSentMs = -1;
        long finalMs = -1;

        try
        {
            await socket.ConnectAsync(new Uri(endpoint), timeout.Token);
            connectMs = stopwatch.ElapsedMilliseconds;
            await SendJsonAsync(socket, new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "asr",
                    function = "recognition",
                    model,
                    parameters = new { sample_rate = 16000, format = "pcm" },
                    input = new { },
                },
            }, timeout.Token);

            var sender = Task.Run(async () =>
            {
                // 1:1 实时速率：每帧 3200 字节 = 100ms（16kHz/单声道/16bit），送完一帧等 100ms。
                foreach (var chunk in Chunk(pcm, AsrFrameBytes))
                {
                    await socket.SendAsync(chunk, WebSocketMessageType.Binary, true, timeout.Token);
                    await Task.Delay(AsrFrameIntervalMs, timeout.Token);
                }

                // 静音收尾：模拟 VAD 判定句尾后的静音，让服务端自然触发终结，而不是靠 finish-task 硬切。
                var silenceBytes = AsrSilenceMs * AsrBytesPerMillisecond;
                var silence = new byte[silenceBytes];
                for (var offset = 0; offset < silenceBytes; offset += AsrFrameBytes)
                {
                    var size = Math.Min(AsrFrameBytes, silenceBytes - offset);
                    await socket.SendAsync(silence.AsMemory(offset, size), WebSocketMessageType.Binary, true, timeout.Token);
                    await Task.Delay(AsrFrameIntervalMs, timeout.Token);
                }

                await SendJsonAsync(socket, new
                {
                    header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                    payload = new { input = new { } },
                }, timeout.Token);
                finishSentMs = stopwatch.ElapsedMilliseconds;
            }, timeout.Token);

            while (!timeout.IsCancellationRequested)
            {
                var (kind, payload) = await ReceiveAsync(socket, timeout.Token);
                if (kind != WebSocketMessageType.Text)
                {
                    continue;
                }

                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                var @event = root.GetProperty("header").TryGetProperty("event", out var eventElement) ? eventElement.GetString() : null;
                var payloadElement = root.TryGetProperty("payload", out var p) ? p : default;

                if (@event == "result-generated" && payloadElement.ValueKind == JsonValueKind.Object)
                {
                    if (payloadElement.TryGetProperty("output", out var output)
                        && output.TryGetProperty("sentence", out var sentence)
                        && sentence.TryGetProperty("text", out var textElement))
                    {
                        // 服务端每条 result-generated 给的是该句的最新完整文本，必须覆盖而不是追加；
                        // 追加会把同一句按事件次数重复拼接（表现为「多字/重复」）。
                        recognizedText = textElement.GetString() ?? recognizedText;
                        sentenceEvents++;

                        var raw = sentence.GetRawText();
                        lastSentenceRaw = raw;
                        if (sentenceSamples.Count < 3)
                        {
                            sentenceSamples.Add(raw);
                        }
                    }

                    if (payloadElement.TryGetProperty("usage", out var usage)
                        && usage.TryGetProperty("duration", out var d)
                        && d.ValueKind == JsonValueKind.Number)
                    {
                        duration = d.GetDouble();
                    }
                }
                else if (@event == "task-finished")
                {
                    finalMs = stopwatch.ElapsedMilliseconds;
                    break;
                }
                else if (@event == "task-failed")
                {
                    Console.WriteLine($"[live] 识别：FAIL {ExtractError(root)}");
                    return false;
                }
            }

            await sender;

            if (finalMs < 0)
            {
                Console.WriteLine("[live] 识别：FAIL 超时未收到 task-finished");
                return false;
            }

            var recognized = recognizedText.Trim();
            var finalizeMs = finishSentMs >= 0 ? finalMs - finishSentMs : -1;
            Console.WriteLine($"[live] 识别：PASS 连接 {connectMs}ms，送音频（{pcm.Length / 32000.0:F2}s + {AsrSilenceMs}ms 静音收尾）至 finish-task 共 {finishSentMs}ms，总耗时 {finalMs}ms");
            Console.WriteLine($"[live] 识别：终结延迟（finish-task 发出 → task-finished）{finalizeMs}ms，预算 P50 150ms / P95 350ms");
            Console.WriteLine($"[live] 识别：识别文本「{recognized}」（result-generated {sentenceEvents} 次，按最新完整文本覆盖）");
            foreach (var sample in sentenceSamples)
            {
                Console.WriteLine($"[live] 识别事件样例：{ExtractMessage(sample)}");
            }

            if (lastSentenceRaw.Length > 0 && sentenceSamples.All(sample => sample != lastSentenceRaw))
            {
                Console.WriteLine($"[live] 识别末条事件：{ExtractMessage(lastSentenceRaw)}");
            }
            Console.WriteLine($"[live] 识别用量：音频 {duration:F2}s（服务端计费口径）");
            return recognized.Length > 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[live] 识别：FAIL {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>合成不可用时，识别探针退回官方示例音频（16kHz/单声道/16bit WAV，来自百炼 Fun-ASR 文档）。</summary>
    private static async Task<byte[]> TryLoadSampleAudioAsync()
    {
        Console.WriteLine("[live] 识别：合成未产出音频，尝试下载官方示例音频…");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var wav = await http.GetByteArrayAsync(SampleAudioUrl);
            var pcm = ExtractPcm(wav);

            // 控制成本：最多只送 5 秒音频进识别。
            const int maxBytes = 16000 * 2 * 5;
            if (pcm.Length > maxBytes)
            {
                pcm = pcm[..maxBytes];
            }

            Console.WriteLine($"[live] 识别：示例音频就绪 {pcm.Length} 字节（{pcm.Length / 32000.0:F2}s）");
            return pcm;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[live] 识别：示例音频不可用 {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    private static byte[] ExtractPcm(byte[] wav)
    {
        if (wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF")
        {
            return wav;
        }

        var offset = 12;
        while (offset + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, offset, 4);
            var size = BitConverter.ToInt32(wav, offset + 4);
            if (id == "data")
            {
                var start = offset + 8;
                var length = Math.Clamp(size, 0, wav.Length - start);
                return wav[start..(start + length)];
            }

            offset += 8 + size + (size % 2);
        }

        return wav;
    }

    /// <summary>providers.asr.type 是供应商选择器，不是模型名；探针据此映射到主选模型。</summary>
    private static string ResolveAsrModel(string type) => type.ToLowerInvariant() switch
    {
        "aliyun" => "fun-asr-realtime",
        _ => type,
    };

    private static async Task SendJsonAsync(ClientWebSocket socket, object message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task<(WebSocketMessageType Kind, byte[] Payload)> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);

            if (result.EndOfMessage)
            {
                return (result.MessageType, stream.ToArray());
            }
        }
    }

    private static IEnumerable<byte[]> Chunk(byte[] source, int size)
    {
        for (var offset = 0; offset < source.Length; offset += size)
        {
            var length = Math.Min(size, source.Length - offset);
            var chunk = new byte[length];
            Array.Copy(source, offset, chunk, 0, length);
            yield return chunk;
        }
    }

    private static string ExtractError(JsonElement root)
    {
        var header = root.GetProperty("header");
        var code = header.TryGetProperty("error_code", out var c) ? c.GetString() : null;
        var message = header.TryGetProperty("error_message", out var m) ? m.GetString() : null;
        return $"{code}: {message}";
    }

    private static string ExtractMessage(string body) =>
        body.Length <= 300 ? body : body[..300] + "…";

    private static string Read(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : "?";
}
