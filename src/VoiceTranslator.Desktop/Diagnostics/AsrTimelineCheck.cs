using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Providers.Aliyun;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// ASR 终结延迟归因探针：M1 实测 7.65s 音频上 finish-task → task-finished 约 0.9s。
/// 在同一连接内依次跑多组条件（音频长度 / 尾部静音长度 / 送音频速率），并并发收包，
/// 记录首个 <c>sentence_end</c> 与 <c>task-finished</c> 相对「源语音结束」的时刻；
/// 最后用生产实现 <see cref="AliyunSpeechRecognizer"/> 跑同条件，量化本地收包与协议封装的额外开销。
/// 源音频为 TTS 自环产物，只用于计时归因，不代表识别准确率。
/// </summary>
internal static class AsrTimelineCheck
{
    private const string ShortSentence = "今天天气很好，我们下午去公园散步吧。";

    private const string LongSentence =
        "今天天气很好，我们下午去公园散步吧。顺便去看看附近新开的那家书店，听说里面还有咖啡区。";

    /// <summary>100ms 帧：16kHz / 单声道 / 16bit。</summary>
    private const int FrameBytes = 3200;

    private const int FrameIntervalMs = 100;

    private const double BytesPerSecond = 32000;

    public static async Task<int> RunAsync(AppConfiguration configuration)
    {
        var asr = configuration.Providers.Asr;
        var tts = configuration.Providers.Tts;

        Console.WriteLine("[asr] ASR 终结延迟归因（单连接多条件，真实调用）");

        if (!asr.HasApiKey || !tts.HasApiKey)
        {
            Console.WriteLine("[asr] FAIL：需要 providers.asr 与 providers.tts 的密钥（自环音频由 TTS 合成）。");
            return 1;
        }

        if (!string.Equals(asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[asr] FAIL：providers.asr.type={asr.Type}，本探针只实现 aliyun（fun-asr-realtime）。");
            return 1;
        }

        await using var synthesizer = new AliyunSpeechSynthesizer(tts.ApiKey, tts.Type, tts.Voice, tts.Speed);
        Console.WriteLine("[asr] 合成源音频（自环）…");
        var longPcm = await SynthesizeAsync(synthesizer, LongSentence);
        var shortPcm = await SynthesizeAsync(synthesizer, ShortSentence);
        Console.WriteLine($"[asr] 长句 {longPcm.Length / BytesPerSecond:F2}s，短句 {shortPcm.Length / BytesPerSecond:F2}s");

        var conditions = new List<Condition>
        {
            new("A 长句 + 300ms 尾静音 + 1:1", longPcm, 300, Pace: true),
            new("B 长句 + 0ms 尾静音 + 1:1", longPcm, 0, Pace: true),
            new("C 长句 + 1000ms 尾静音 + 1:1", longPcm, 1000, Pace: true),
            new("D 短句 + 300ms 尾静音 + 1:1", shortPcm, 300, Pace: true),
            new("E 长句 + 300ms 尾静音 + 极速送（不按实时节奏）", longPcm, 300, Pace: false),
            new("F 长句 + 300ms 尾静音 + 1:1（重复 A，同时验证连接复用）", longPcm, 300, Pace: true),
        };

        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint)
            ? AliyunSpeechRecognizer.DefaultEndpoint
            : new Uri(asr.Endpoint);

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {asr.ApiKey}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(240));
        var clock = Stopwatch.StartNew();

        try
        {
            await socket.ConnectAsync(endpoint, timeout.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[asr] FAIL 建连：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        var connectMs = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"[asr] 已连接 {endpoint}（{connectMs:F0}ms，仅一次）");

        var results = new List<(Condition Condition, RunTiming? Timing)>();
        foreach (var condition in conditions)
        {
            Console.WriteLine();
            Console.WriteLine($"[asr] {condition.Name}");
            results.Add((condition, await RunRawAsync(socket, condition, clock, timeout.Token)));
        }

        Console.WriteLine();
        Console.WriteLine("[asr] G 生产实现对照（AliyunSpeechRecognizer，长句 + 300ms 尾静音 + 1:1）");
        var production = await RunProductionAsync(asr, longPcm, clock);

        PrintSummary(results, production);
        return results.All(result => result.Timing is not null) && production is not null ? 0 : 1;
    }

    private static async Task<RunTiming?> RunRawAsync(
        ClientWebSocket socket,
        Condition condition,
        Stopwatch clock,
        CancellationToken cancellationToken)
    {
        var taskId = Guid.NewGuid().ToString("N");
        var events = new List<ObservedEvent>();
        var receiverFailed = false;

        try
        {
            // 先启动并发收包，才能记录 sentence_end 的真实到达时刻（而不是被 finish-task 之后的读取时刻掩盖）。
            var receiver = Task.Run(async () =>
            {
                while (true)
                {
                    var (kind, payload) = await ReceiveAsync(socket, cancellationToken);
                    if (kind != WebSocketMessageType.Text)
                    {
                        continue;
                    }

                    var at = clock.Elapsed;
                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    var name = root.GetProperty("header").TryGetProperty("event", out var eventElement)
                        ? eventElement.GetString()
                        : null;

                    var sentenceEnd = false;
                    var text = string.Empty;
                    if (name == "result-generated")
                    {
                        TryReadSentence(root, out sentenceEnd, out text);
                    }

                    var isFailed = name == "task-failed";
                    events.Add(new ObservedEvent(name, at, sentenceEnd, text, isFailed ? ReadError(root) : null));

                    if (name is "task-finished" or "task-failed")
                    {
                        return;
                    }
                }
            }, cancellationToken);

            await SendJsonAsync(socket, new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "asr",
                    function = "recognition",
                    model = AliyunSpeechRecognizer.DefaultModel,
                    parameters = new { sample_rate = 16000, format = "pcm" },
                    input = new { },
                },
            }, cancellationToken);

            var speechEnd = clock.Elapsed;
            foreach (var chunk in Chunk(condition.Pcm, FrameBytes))
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
                speechEnd = clock.Elapsed;
                if (condition.Pace)
                {
                    await Task.Delay(FrameIntervalMs, cancellationToken);
                }
            }

            var silence = new byte[FrameBytes];
            for (var sent = 0; sent < condition.SilenceMilliseconds; sent += FrameIntervalMs)
            {
                await socket.SendAsync(silence, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
                if (condition.Pace)
                {
                    await Task.Delay(FrameIntervalMs, cancellationToken);
                }
            }

            var lastFrame = clock.Elapsed;
            await SendJsonAsync(socket, new
            {
                header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                payload = new { input = new { } },
            }, cancellationToken);
            var finishSent = clock.Elapsed;

            await receiver;
            var finished = clock.Elapsed;
            receiverFailed = events.Any(item => item.Name == "task-failed");

            var timing = new RunTiming(
                condition,
                speechEnd,
                lastFrame,
                finishSent,
                events.FirstOrDefault(item => item.SentenceEnd)?.At,
                events.FirstOrDefault()?.At ?? finishSent,
                finished,
                events);

            PrintTiming(timing);
            return receiverFailed ? null : timing;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[asr]   FAIL {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            // task-failed 会关闭连接；失败后不再复用，避免影响后续条件。
            if (receiverFailed || socket.State != WebSocketState.Open)
            {
                Console.WriteLine("[asr]   连接不可复用，后续条件将失败。");
            }
        }
    }

    private static async Task<TimeSpan?> RunProductionAsync(AsrConfiguration asr, byte[] pcm, Stopwatch clock)
    {
        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint)
            ? AliyunSpeechRecognizer.DefaultEndpoint
            : new Uri(asr.Endpoint);

        try
        {
            await using var recognizer = new AliyunSpeechRecognizer(asr.ApiKey, AliyunSpeechRecognizer.DefaultModel, endpoint);
            await using var session = await recognizer.StartSessionAsync(CancellationToken.None);

            foreach (var chunk in Chunk(pcm, FrameBytes))
            {
                await session.SendAsync(chunk, CancellationToken.None);
                await Task.Delay(FrameIntervalMs);
            }

            var silence = new byte[FrameBytes];
            for (var sent = 0; sent < 300; sent += FrameIntervalMs)
            {
                await session.SendAsync(silence, CancellationToken.None);
                await Task.Delay(FrameIntervalMs);
            }

            var finishStart = clock.Elapsed;
            var text = await session.FinishAsync(CancellationToken.None);
            var finishEnd = clock.Elapsed;

            Console.WriteLine($"[asr]   FinishAsync 耗时 {(finishEnd - finishStart).TotalMilliseconds:F0}ms（含 finish-task 发送、全部收包与 JSON 解析），文本「{text}」");
            return finishEnd - finishStart;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[asr]   FAIL {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void PrintTiming(RunTiming timing)
    {
        var speechEnd = timing.SpeechEnd;
        var firstEvent = $"{Signed(timing.FirstEvent - speechEnd)}（中间结果，早于源语音结束属正常）";
        var sentenceEnd = timing.FirstSentenceEnd is { } sentence ? Signed(sentence - speechEnd) : "未出现";
        var sentenceToFinish = timing.FirstSentenceEnd is { } s
            ? $"{(timing.Finished - s).TotalMilliseconds:F0}ms"
            : "—";
        var tail = timing.Events
            .TakeLast(4)
            .Select(item => $"{item.Name}{(item.SentenceEnd ? "(end)" : string.Empty)}@{Signed(item.At - speechEnd)}");

        Console.WriteLine($"[asr]   末帧（含尾静音）：{Signed(timing.LastFrame - speechEnd)}");
        Console.WriteLine($"[asr]   finish-task：{Signed(timing.FinishSent - speechEnd)}");
        Console.WriteLine($"[asr]   首条事件：{firstEvent}；首个 sentence_end：{sentenceEnd}（事件 {timing.Events.Count} 条）");
        Console.WriteLine($"[asr]   末 4 条事件：{string.Join(" → ", tail)}");
        Console.WriteLine($"[asr]   task-finished 距源语音结束：{Signed(timing.Finished - speechEnd)}");
        Console.WriteLine($"[asr]   finish-task → task-finished：{(timing.Finished - timing.FinishSent).TotalMilliseconds:F0}ms；sentence_end → task-finished：{sentenceToFinish}");
        Console.WriteLine($"[asr]   识别文本：「{Truncate(timing.Text)}」");
    }

    private static void PrintSummary(List<(Condition Condition, RunTiming? Timing)> results, TimeSpan? production)
    {
        Console.WriteLine();
        Console.WriteLine("[asr] 汇总（时刻均相对「源语音结束」；识别完成 = task-finished）");
        Console.WriteLine("[asr]   条件 | 语音 | 尾静音 | 送速 | 首事件 | sentence_end | 识别完成 | finish→finished");

        foreach (var (condition, timing) in results)
        {
            if (timing is null)
            {
                Console.WriteLine($"[asr]   {condition.Name} | FAIL");
                continue;
            }

            var speechSeconds = condition.Pcm.Length / BytesPerSecond;
            var sentence = timing.FirstSentenceEnd is { } s
                ? Signed(s - timing.SpeechEnd)
                : "未出现";
            Console.WriteLine(
                $"[asr]   {condition.Name} | {speechSeconds:F2}s | {condition.SilenceMilliseconds}ms | " +
                $"{(condition.Pace ? "1:1" : "极速")} | {Signed(timing.FirstEvent - timing.SpeechEnd)} | " +
                $"{sentence} | {Signed(timing.Finished - timing.SpeechEnd)} | " +
                $"{(timing.Finished - timing.FinishSent).TotalMilliseconds:F0}ms");
        }

        if (production is { } duration)
        {
            Console.WriteLine($"[asr]   G 生产实现 FinishAsync：{duration.TotalMilliseconds:F0}ms（对照 A 的 finish→finished）");
        }
    }

    private static async Task<byte[]> SynthesizeAsync(AliyunSpeechSynthesizer synthesizer, string text)
    {
        using var stream = new MemoryStream();
        await foreach (var frame in synthesizer.SynthesizeAsync(text, CancellationToken.None))
        {
            stream.Write(frame.Span);
        }

        return stream.ToArray();
    }

    private static async Task SendJsonAsync(ClientWebSocket socket, object message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    private static async Task<(WebSocketMessageType Kind, byte[] Payload)> ReceiveAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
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

    private static bool TryReadSentence(JsonElement root, out bool sentenceEnd, out string text)
    {
        sentenceEnd = false;
        text = string.Empty;

        if (!root.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("output", out var output)
            || !output.TryGetProperty("sentence", out var sentence))
        {
            return false;
        }

        if (sentence.TryGetProperty("sentence_end", out var endElement) && endElement.ValueKind == JsonValueKind.True)
        {
            sentenceEnd = true;
        }

        if (sentence.TryGetProperty("text", out var textElement) && textElement.GetString() is { } value)
        {
            text = value;
        }

        return true;
    }

    private static string ReadError(JsonElement root)
    {
        var header = root.GetProperty("header");
        var code = header.TryGetProperty("error_code", out var codeElement) ? codeElement.GetString() : null;
        var message = header.TryGetProperty("error_message", out var messageElement) ? messageElement.GetString() : null;
        return $"{code}: {message}";
    }

    /// <summary>相对源语音结束的有符号毫秒数：负值表示该事件早于语音结束（流式中间结果）。</summary>
    private static string Signed(TimeSpan offset) =>
        $"{(offset < TimeSpan.Zero ? "-" : "+")}{Math.Abs(offset.TotalMilliseconds):F0}ms";

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "…";

    private sealed record Condition(string Name, byte[] Pcm, int SilenceMilliseconds, bool Pace);

    private sealed record ObservedEvent(string? Name, TimeSpan At, bool SentenceEnd, string Text, string? Error);

    private sealed record RunTiming(
        Condition Condition,
        TimeSpan SpeechEnd,
        TimeSpan LastFrame,
        TimeSpan FinishSent,
        TimeSpan? FirstSentenceEnd,
        TimeSpan FirstEvent,
        TimeSpan Finished,
        IReadOnlyList<ObservedEvent> Events)
    {
        public string Text => Events.LastOrDefault(item => item.Text.Length > 0)?.Text ?? string.Empty;
    }
}
