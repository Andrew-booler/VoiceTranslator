using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 翻译与合成的计时口径复核（对应 P-02 之后的排查要求）：
/// ① 翻译：冷/热连接的「请求 → 响应头 → 响应体 → 解析」拆分，判断是否把建连或本地处理算进服务端耗时；
/// ② 合成：裸协议拆分「建连 → run-task → task-started → 首帧 → 结束」，再与生产实现对照；
/// ③ 本地入队：测量 16k→设备混音格式重采样与声道复制的单帧耗时，量化 SL 终点打点漏计的部分。
/// </summary>
internal static class ProviderTimingCheck
{
    private const string Sentence = "今天天气很好，我们下午去公园散步吧。";

    private const string Translation = "The weather is nice today. Let's go for a walk in the park this afternoon.";

    public static async Task<int> RunAsync(AppConfiguration configuration)
    {
        var providers = configuration.Providers;
        if (!providers.Mt.HasApiKey || !providers.Tts.HasApiKey)
        {
            Console.WriteLine("[timing] FAIL：需要 providers.mt 与 providers.tts 的密钥。");
            return 1;
        }

        Console.WriteLine("[timing] 翻译与合成计时口径复核（真实调用）");
        var ok = true;

        Console.WriteLine();
        Console.WriteLine("[timing] 1) 翻译：生产实现 3 次（第 1 次为冷连接）");
        ok &= await CheckProductionTranslationAsync(providers.Mt);

        Console.WriteLine();
        Console.WriteLine("[timing] 2) 翻译：裸 HTTP 拆分（同一 HttpClient，第 1 次冷、第 2 次热）");
        ok &= await CheckTranslationBreakdownAsync(providers.Mt);

        Console.WriteLine();
        Console.WriteLine("[timing] 3) 合成：裸协议拆分（同一连接，第 1 次含建连、第 2 次热）");
        ok &= await CheckSynthesisBreakdownAsync(providers.Tts);

        Console.WriteLine();
        Console.WriteLine("[timing] 4) 合成：生产实现 2 次（首帧 vs 总时长，含连接复用）");
        ok &= await CheckProductionSynthesisAsync(providers.Tts);

        Console.WriteLine();
        Console.WriteLine("[timing] 5) 本地入队：16k 单声道 → 设备混音格式");
        CheckLocalConversion();

        Console.WriteLine();
        Console.WriteLine($"[timing] 结果：{(ok ? "PASS（三项拆分均完成）" : "FAIL（见上）")}");
        return ok ? 0 : 1;
    }

    private static async Task<bool> CheckProductionTranslationAsync(MtConfiguration mt)
    {
        var translator = new AliyunTranslator(mt.ApiKey, mt.Type);

        for (var run = 1; run <= 3; run++)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var text = await translator.TranslateAsync(Sentence, Language.Zh, Language.En, CancellationToken.None);
                Console.WriteLine($"[timing]   第 {run} 次 TranslateAsync：{stopwatch.Elapsed.TotalMilliseconds:F0}ms（{text.Length} 字符，整段译文即首包，D-11）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> CheckTranslationBreakdownAsync(MtConfiguration mt)
    {
        // 翻译与合成目前只有官方默认端点（配置项只有 ASR 暴露 endpoint）。
        var endpoint = AliyunTranslator.DefaultEndpoint;
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        for (var run = 1; run <= 2; run++)
        {
            var payload = new
            {
                model = mt.Type,
                messages = new object[]
                {
                    new { role = "user", content = $"Translate the following text into English. Output the translation only, without explanation, prefixes or quotes:\n{Sentence}" },
                },
                temperature = 0.1,
            };

            var stopwatch = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mt.ApiKey);

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
                var headersAt = stopwatch.Elapsed;
                var body = await response.Content.ReadAsStringAsync(CancellationToken.None);
                var bodyAt = stopwatch.Elapsed;

                using var document = JsonDocument.Parse(body);
                var content = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
                var parseAt = stopwatch.Elapsed;

                Console.WriteLine(
                    $"[timing]   第 {run} 次（{(run == 1 ? "冷连接" : "热连接")}）：响应头 {headersAt.TotalMilliseconds:F0}ms、" +
                    $"响应体完成 {bodyAt.TotalMilliseconds:F0}ms（+{(bodyAt - headersAt).TotalMilliseconds:F0}ms）、" +
                    $"解析完成 {parseAt.TotalMilliseconds:F0}ms（+{(parseAt - bodyAt).TotalMilliseconds:F1}ms，{content.Length} 字符）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> CheckSynthesisBreakdownAsync(TtsConfiguration tts)
    {
        var endpoint = AliyunSpeechSynthesizer.DefaultEndpoint;

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {tts.ApiKey}");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await socket.ConnectAsync(endpoint, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[timing]   建连 FAIL：{ex.GetType().Name}: {ex.Message}");
            return false;
        }

        var connectAt = stopwatch.Elapsed;

        for (var run = 1; run <= 2; run++)
        {
            var taskId = Guid.NewGuid().ToString("N");
            try
            {
                var runTaskAt = stopwatch.Elapsed;
                await SendJsonAsync(socket, new
                {
                    header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                    payload = new
                    {
                        task_group = "audio",
                        task = "tts",
                        function = "SpeechSynthesizer",
                        model = tts.Type,
                        parameters = new
                        {
                            text_type = "PlainText",
                            voice = string.IsNullOrWhiteSpace(tts.Voice) ? AliyunSpeechSynthesizer.DefaultVoice : tts.Voice,
                            format = "pcm",
                            sample_rate = 16000,
                            volume = 50,
                            rate = tts.Speed,
                            pitch = 1,
                            enable_ssml = false,
                        },
                        input = new { },
                    },
                });

                // 等待 task-started
                TimeSpan startedAt;
                while (true)
                {
                    var (kind, payload) = await ReceiveAsync(socket);
                    if (kind != WebSocketMessageType.Text)
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(payload);
                    var name = ReadEventName(document.RootElement);
                    if (name == "task-started")
                    {
                        startedAt = stopwatch.Elapsed;
                        break;
                    }

                    if (name == "task-failed")
                    {
                        Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ReadError(document.RootElement)}");
                        return false;
                    }
                }

                await SendJsonAsync(socket, new
                {
                    header = new { action = "continue-task", task_id = taskId, streaming = "duplex" },
                    payload = new { input = new { text = Translation } },
                });
                await SendJsonAsync(socket, new
                {
                    header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                    payload = new { input = new { } },
                });
                var textSentAt = stopwatch.Elapsed;

                TimeSpan? firstFrameAt = null;
                TimeSpan? secondFrameAt = null;
                var firstFrameBytes = 0;
                var frames = 0;
                var bytes = 0;
                TimeSpan finishedAt;

                while (true)
                {
                    var (kind, payload) = await ReceiveAsync(socket);
                    if (kind == WebSocketMessageType.Binary)
                    {
                        frames++;
                        bytes += payload.Length;
                        firstFrameAt ??= stopwatch.Elapsed;
                        if (frames == 2)
                        {
                            secondFrameAt = stopwatch.Elapsed;
                        }

                        if (frames == 1)
                        {
                            firstFrameBytes = payload.Length;
                        }

                        continue;
                    }

                    using var document = JsonDocument.Parse(payload);
                    var name = ReadEventName(document.RootElement);
                    if (name == "task-finished")
                    {
                        finishedAt = stopwatch.Elapsed;
                        break;
                    }

                    if (name == "task-failed")
                    {
                        Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ReadError(document.RootElement)}");
                        return false;
                    }
                }

                var first = firstFrameAt ?? finishedAt;
                var secondGap = secondFrameAt is { } second
                    ? $"{(second - first).TotalMilliseconds:F0}ms"
                    : "—";
                Console.WriteLine(
                    $"[timing]   第 {run} 次（{(run == 1 ? $"首次，建连 {connectAt.TotalMilliseconds:F0}ms" : "复用连接")}）：" +
                    $"run-task→task-started {(startedAt - runTaskAt).TotalMilliseconds:F0}ms、" +
                    $"投文本→首帧 {(first - textSentAt).TotalMilliseconds:F0}ms、" +
                    $"首帧 {firstFrameBytes} 字节（{firstFrameBytes / 32.0:F0}ms 音频）、" +
                    $"首帧→第二帧 {secondGap}、" +
                    $"总时长 {(finishedAt - textSentAt).TotalMilliseconds:F0}ms（{frames} 帧/{bytes / 32000.0:F2}s 音频）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> CheckProductionSynthesisAsync(TtsConfiguration tts)
    {
        await using var synthesizer = new AliyunSpeechSynthesizer(tts.ApiKey, tts.Type, tts.Voice, tts.Speed);

        for (var run = 1; run <= 2; run++)
        {
            var stopwatch = Stopwatch.StartNew();
            var frames = 0;
            TimeSpan firstFrameAt = TimeSpan.Zero;
            var bytes = 0;

            try
            {
                await foreach (var frame in synthesizer.SynthesizeAsync(Translation, CancellationToken.None))
                {
                    if (frames == 0)
                    {
                        firstFrameAt = stopwatch.Elapsed;
                    }

                    frames++;
                    bytes += frame.Length;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[timing]   第 {run} 次 FAIL：{ex.GetType().Name}: {ex.Message}");
                return false;
            }

            Console.WriteLine(
                $"[timing]   第 {run} 次 SynthesizeAsync：首帧 {firstFrameAt.TotalMilliseconds:F0}ms、" +
                $"总时长 {stopwatch.Elapsed.TotalMilliseconds:F0}ms（{frames} 帧/{bytes / 32000.0:F2}s 音频，建连累计 {synthesizer.ConnectionCount} 次）");
        }

        return true;
    }

    private static void CheckLocalConversion()
    {
        using var player = new WasapiPcmPlayer();
        var frame = new byte[3200];
        var format = player.MixFormat;

        // 预热，避免 JIT 计入
        PcmConverter.ToDeviceFormat(frame, format);

        var stopwatch = Stopwatch.StartNew();
        const int iterations = 100;
        for (var index = 0; index < iterations; index++)
        {
            PcmConverter.ToDeviceFormat(frame, format);
        }

        stopwatch.Stop();
        var average = stopwatch.Elapsed.TotalMilliseconds / iterations;
        Console.WriteLine(
            $"[timing]   100ms 帧 → {format.SampleRate}Hz/{format.Channels}ch/{format.BitsPerSample}bit：" +
            $"{iterations} 次共 {stopwatch.Elapsed.TotalMilliseconds:F1}ms，单帧平均 {average:F2}ms");
        Console.WriteLine("[timing]   说明：SL 终点已改为「首帧经播放回调入队完成后」打点（本次修正），" +
                          "上述转换耗时计入 SL，单帧 0.06ms 量级；AddSamples 为批量拷贝，量级更小。");
    }

    private static async Task SendJsonAsync(ClientWebSocket socket, object message)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private static async Task<(WebSocketMessageType Kind, byte[] Payload)> ReceiveAsync(ClientWebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return (result.MessageType, stream.ToArray());
            }
        }
    }

    private static string? ReadEventName(JsonElement root) =>
        root.GetProperty("header").TryGetProperty("event", out var element) ? element.GetString() : null;

    private static string ReadError(JsonElement root)
    {
        var header = root.GetProperty("header");
        var code = header.TryGetProperty("error_code", out var codeElement) ? codeElement.GetString() : null;
        var message = header.TryGetProperty("error_message", out var messageElement) ? messageElement.GetString() : null;
        return $"{code}: {message}";
    }
}
