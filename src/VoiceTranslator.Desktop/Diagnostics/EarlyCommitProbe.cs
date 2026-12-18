using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Providers.Aliyun;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 提前送翻的前置实验：验证多句连续语音场景里 ASR 的 <c>sentence_end</c> 是否早于整段结束（finish-task → task-finished）。
/// 现有 <c>--verify-asr-timeline</c> 每个条件只有一句话，终结事件与整段结束天然同一时刻，测不出提前量。
/// 本探针把 3～4 句合成音频拼接后按实时节奏送入同一识别任务，全程延迟发 finish-task，
/// 逐句记录：首字产出时刻、<c>sentence_end=true</c> 到达时刻、文本，以及整段 <c>task-finished</c> 时刻。
/// 同时对比 <c>max_sentence_silence</c>（服务端 VAD 断句静音阈值，默认 1300ms）不同取值的影响。
/// 只做计时与协议取证，不代表识别准确率，也不改动生产管线。
/// </summary>
internal static class EarlyCommitProbe
{
    /// <summary>4 句连续语音（句末标点由 TTS 合成时自带）。</summary>
    private static readonly string[] Sentences =
    [
        "今天天气很好，我们下午去公园散步吧。",
        "顺便去看看附近新开的那家书店。",
        "听说里面还有咖啡区，可以坐下来慢慢看。",
        "如果时间来得及，我们再去吃碗面。",
    ];

    /// <summary>约 12 秒的单句长文本，用于观察长时间没有终结事件时服务端是否会给 sentence_end。</summary>
    private const string LongSentence =
        "今天天气很好，我们下午去公园散步吧，顺便去看看附近新开的那家书店，"
        + "听说里面还有咖啡区，可以坐下来慢慢看，如果时间来得及，我们再去吃碗面，"
        + "然后沿着河边走一走，看看傍晚的灯光，最后再坐地铁回家。";

    /// <summary>100ms 帧：16kHz / 单声道 / 16bit。</summary>
    private const int FrameBytes = 3200;

    private const int FrameIntervalMs = 100;

    public static async Task<int> RunAsync(AppConfiguration configuration)
    {
        var asr = configuration.Providers.Asr;
        var tts = configuration.Providers.Tts;

        Console.WriteLine("[early] 提前送翻前置实验：多句连续语音的 sentence_end 提前量（真实调用）");

        if (!asr.HasApiKey || !tts.HasApiKey)
        {
            Console.WriteLine("[early] FAIL：需要 providers.asr 与 providers.tts 的密钥（源音频由 TTS 合成）。");
            return 1;
        }

        if (!string.Equals(asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[early] FAIL：providers.asr.type={asr.Type}，本探针只实现 aliyun（fun-asr-realtime）。");
            return 1;
        }

        await using var synthesizer = new AliyunSpeechSynthesizer(tts.ApiKey, tts.Type, tts.Voice, tts.Speed);
        Console.WriteLine("[early] 逐句合成（后续按需拼接，相接处可插入短静音）…");

        var parts = new List<byte[]>();
        var synthClock = Stopwatch.StartNew();
        foreach (var sentence in Sentences)
        {
            var part = await SynthesizeAsync(synthesizer, sentence);
            Console.WriteLine(
                $"[early]   合成「{Truncate(sentence)}」→ {part.Length / 32000.0:F2}s，累计 {synthClock.Elapsed.TotalSeconds:F1}s");
            parts.Add(part);
        }

        Console.WriteLine("[early] 合成约 12s 长句…");
        var longPcm = await SynthesizeAsync(synthesizer, LongSentence);

        var seamless = Concatenate(parts, pauseMs: 0);
        var paused300 = Concatenate(parts, pauseMs: 300);

        Console.WriteLine(
            $"[early] 无缝多句 {seamless.Length / 32000.0:F2}s；300ms 停顿多句 {paused300.Length / 32000.0:F2}s；长句 {longPcm.Length / 32000.0:F2}s");

        var conditions = new List<Condition>
        {
            new("A 4 句无缝（max_sentence_silence 默认 1300ms）", seamless, null),
            new("B 4 句 300ms 停顿（默认 1300ms）", paused300, null),
            new("C 4 句 300ms 停顿（max_sentence_silence=300ms）", paused300, 300),
            new("D 4 句无缝（max_sentence_silence=300ms）", seamless, 300),
            new("E 单句长文本约 12s（默认 1300ms）", longPcm, null),
        };

        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint)
            ? AliyunSpeechRecognizer.DefaultEndpoint
            : new Uri(asr.Endpoint);

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {asr.ApiKey}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(300));
        var clock = Stopwatch.StartNew();

        try
        {
            await socket.ConnectAsync(endpoint, timeout.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early] FAIL 建连：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"[early] 已连接 {endpoint}");

        var results = new List<RunResult>();
        foreach (var condition in conditions)
        {
            var result = await RunConditionAsync(socket, condition, clock, timeout.Token);
            if (result is not null)
            {
                results.Add(result);
            }
        }

        PrintSummary(results);

        var pass = results.Any(result =>
            result.Events.Count(item => item.SentenceEnd) >= 2
            && result.Events
                .Where(item => item.SentenceEnd)
                .Any(item => result.Finished - item.At > TimeSpan.FromMilliseconds(200)));

        Console.WriteLine(pass
            ? "[early] 结论：某个条件下 sentence_end 明显早于整段结束，提前送翻有可利用的提前量。"
            : "[early] 结论：未观察到 sentence_end 明显早于整段结束，按约定应停止改动管线并报告。");
        return pass ? 0 : 1;
    }

    private static byte[] Concatenate(IReadOnlyList<byte[]> parts, int pauseMs)
    {
        var pause = new byte[pauseMs * 32];
        using var stream = new MemoryStream();
        for (var index = 0; index < parts.Count; index++)
        {
            if (index > 0)
            {
                stream.Write(pause);
            }

            stream.Write(parts[index]);
        }

        return stream.ToArray();
    }

    private static async Task<RunResult?> RunConditionAsync(
        ClientWebSocket socket,
        Condition condition,
        Stopwatch clock,
        CancellationToken cancellationToken)
    {
        Console.WriteLine();
        Console.WriteLine($"[early] {condition.Name}");

        if (socket.State != WebSocketState.Open)
        {
            Console.WriteLine("[early]   FAIL 连接不可用（上一条件失败后服务端关闭连接）。");
            return null;
        }

        var taskId = Guid.NewGuid().ToString("N");
        var events = new List<ObservedEvent>();
        var receiverFailed = false;

        try
        {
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
                    var eventName = root.GetProperty("header").TryGetProperty("event", out var eventElement)
                        ? eventElement.GetString()
                        : null;

                    int? sentenceId = null;
                    var sentenceEnd = false;
                    var sentenceBegin = false;
                    var text = string.Empty;
                    if (eventName == "result-generated")
                    {
                        TryReadSentence(root, out sentenceId, out sentenceBegin, out sentenceEnd, out text);
                    }

                    var failed = eventName == "task-failed";
                    events.Add(new ObservedEvent(eventName, at, sentenceId, sentenceBegin, sentenceEnd, text, failed ? ReadError(root) : null));

                    if (eventName is "task-finished" or "task-failed")
                    {
                        return;
                    }
                }
            }, cancellationToken);

            var parameters = new Dictionary<string, object>
            {
                ["sample_rate"] = 16000,
                ["format"] = "pcm",
            };

            if (condition.MaxSentenceSilence is { } silence)
            {
                parameters["max_sentence_silence"] = silence;
            }

            await SendJsonAsync(socket, new
            {
                header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                payload = new
                {
                    task_group = "audio",
                    task = "asr",
                    function = "recognition",
                    model = AliyunSpeechRecognizer.DefaultModel,
                    parameters,
                    input = new { },
                },
            }, cancellationToken);

            foreach (var chunk in Chunk(condition.Pcm, FrameBytes))
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
                await Task.Delay(FrameIntervalMs, cancellationToken);
            }

            var audioEnd = clock.Elapsed;
            await SendJsonAsync(socket, new
            {
                header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                payload = new { input = new { } },
            }, cancellationToken);
            var finishSent = clock.Elapsed;

            await receiver;
            var finished = clock.Elapsed;
            receiverFailed = events.Any(item => item.Name == "task-failed");

            var result = new RunResult(
                condition.Name,
                condition.Pcm.Length / 32000.0,
                audioEnd,
                finishSent,
                finished,
                condition.MaxSentenceSilence,
                events);
            PrintTiming(result);
            return receiverFailed ? null : result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early]   FAIL {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void PrintTiming(RunResult result)
    {
        var audioEnd = result.AudioEnd;
        Console.WriteLine(
            $"[early]   送音频结束（末帧）：{Signed(result.AudioEnd - audioEnd)}；finish-task：{Signed(result.FinishSent - audioEnd)}；task-finished：{Signed(result.Finished - audioEnd)}");

        foreach (var eventItem in result.Events.Where(item => item.Name == "result-generated" && item.Text.Length > 0))
        {
            Console.WriteLine(
                $"[early]     {Signed(eventItem.At - audioEnd)} 句 {eventItem.SentenceId?.ToString() ?? "?"}"
                + $"{(eventItem.SentenceBegin ? "(begin)" : string.Empty)}{(eventItem.SentenceEnd ? "(end)" : string.Empty)}"
                + $"「{Truncate(eventItem.Text)}」");
        }

        foreach (var sentence in SummarizeSentences(result.Events))
        {
            var end = sentence.SentenceEnd is { } endAt ? Signed(endAt - audioEnd) : "未出现";
            var lead = sentence.SentenceEnd is { } e ? $"{(result.Finished - e).TotalMilliseconds:F0}ms" : "—";
            var first = sentence.FirstTextAt is { } firstAt ? Signed(firstAt - audioEnd) : "未出现";
            Console.WriteLine(
                $"[early]   句 {sentence.SentenceId?.ToString() ?? "?"}：首字 {first}；sentence_end {end}；"
                + $"早于 task-finished {lead}；文本「{Truncate(sentence.Text)}」");
        }
    }

    private static void PrintSummary(IReadOnlyList<RunResult> results)
    {
        Console.WriteLine();
        Console.WriteLine("[early] 汇总（时刻均相对「送音频结束」，负值表示早于末帧）");
        Console.WriteLine("[early]   条件 | 音频 | max_sentence_silence | 句 id 数 | sentence_end 数 | 首条 sentence_end | 提前量 | task-finished");

        foreach (var result in results)
        {
            var ends = result.Events.Where(item => item.SentenceEnd).ToArray();
            var sentenceIds = result.Events
                .Where(item => item.SentenceId is not null)
                .Select(item => item.SentenceId!.Value)
                .Distinct()
                .Count();
            var firstEnd = ends.Length > 0 ? Signed(ends[0].At - result.AudioEnd) : "未出现";
            var lead = ends.Length > 0 ? $"{(result.Finished - ends[0].At).TotalMilliseconds:F0}ms" : "—";
            Console.WriteLine(
                $"[early]   {result.Name} | {result.AudioSeconds:F2}s | {result.MaxSentenceSilence?.ToString() ?? "默认"} | "
                + $"{sentenceIds} | {ends.Length} | {firstEnd} | {lead} | {Signed(result.Finished - result.AudioEnd)}");
        }
    }

    /// <summary>按 sentence_id 归并：首字时刻取该句第一条非空文本，终结时刻取最后一条 sentence_end=true。</summary>
    private static List<SentenceSummary> SummarizeSentences(IReadOnlyList<ObservedEvent> events)
    {
        var result = new List<SentenceSummary>();
        foreach (var group in events
                     .Where(item => item.Name == "result-generated" && item.SentenceId is not null)
                     .GroupBy(item => item.SentenceId!.Value)
                     .OrderBy(group => group.Key))
        {
            var firstText = group.FirstOrDefault(item => item.Text.Length > 0);
            var lastText = group.LastOrDefault(item => item.Text.Length > 0);
            var endAt = group.LastOrDefault(item => item.SentenceEnd)?.At;
            result.Add(new SentenceSummary(
                group.Key,
                firstText?.At,
                endAt,
                lastText?.Text ?? string.Empty));
        }

        return result;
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

    private static bool TryReadSentence(
        JsonElement root,
        out int? sentenceId,
        out bool sentenceBegin,
        out bool sentenceEnd,
        out string text)
    {
        sentenceId = null;
        sentenceBegin = false;
        sentenceEnd = false;
        text = string.Empty;

        if (!root.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("output", out var output)
            || !output.TryGetProperty("sentence", out var sentence))
        {
            return false;
        }

        if (sentence.TryGetProperty("sentence_id", out var idElement) && idElement.TryGetInt32(out var id))
        {
            sentenceId = id;
        }

        if (sentence.TryGetProperty("sentence_begin", out var beginElement) && beginElement.ValueKind == JsonValueKind.True)
        {
            sentenceBegin = true;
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

    private static string Signed(TimeSpan offset) =>
        $"{(offset < TimeSpan.Zero ? "-" : "+")}{Math.Abs(offset.TotalMilliseconds):F0}ms";

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "…";

    private sealed record Condition(string Name, byte[] Pcm, int? MaxSentenceSilence);

    private sealed record ObservedEvent(
        string? Name,
        TimeSpan At,
        int? SentenceId,
        bool SentenceBegin,
        bool SentenceEnd,
        string Text,
        string? Error);

    private sealed record SentenceSummary(int? SentenceId, TimeSpan? FirstTextAt, TimeSpan? SentenceEnd, string Text);

    private sealed record RunResult(
        string Name,
        double AudioSeconds,
        TimeSpan AudioEnd,
        TimeSpan FinishSent,
        TimeSpan Finished,
        int? MaxSentenceSilence,
        IReadOnlyList<ObservedEvent> Events);
}
