using System.Text.Json;
using System.Text.Json.Nodes;

namespace VoiceTranslator.Acceptance.Tests.Infrastructure;

/// <summary>
/// 按契约 §4.3/§4.5 构造「替身会话」JSONL，用于 F702-6 的三档样本量（1/35/120）
/// 与 F702-9 的独立重算对照。数值全部由本文件自算，不读取实现。
/// </summary>
internal static class LatencyJsonlFactory
{
    public static string BuildPlaybackSession(int completedCount)
    {
        Assert.InRange(completedCount, 1, 120);

        var sessionId = $"session-20261229-120000-9001";
        var segments = new List<JsonObject>();
        var sl = new List<int>();
        var cf = new List<int>();
        var tl = new List<int>();
        var mt = new List<int>();
        var tts = new List<int>();
        var play = new List<int>();
        var asr = new List<int>();

        for (var i = 0; i < completedCount; i++)
        {
            var start = i * 2000;
            var end = start + 1200 + (i % 5) * 5;
            var commit = end + 700;
            var recognitionStarted = commit + 2;
            var recognitionCompleted = commit + 10;
            var translationStarted = commit + 15;
            var translationCompleted = commit + 250;
            var synthesisStarted = commit + 255;
            var synthesisFirstFrame = commit + 400;
            var firstPlayback = commit + 420 + (i % 7) * 10;
            var ended = commit + 500 + (i % 7) * 10;

            sl.Add(firstPlayback - end);
            cf.Add(firstPlayback - commit);
            tl.Add(translationCompleted - end);
            mt.Add(translationCompleted - translationStarted);
            tts.Add(synthesisFirstFrame - translationCompleted);
            play.Add(firstPlayback - synthesisFirstFrame);
            asr.Add(recognitionCompleted - end);

            segments.Add(new JsonObject
            {
                ["type"] = "segment",
                ["sessionId"] = sessionId,
                ["segmentId"] = "u-" + (i + 1).ToString("D6"),
                ["state"] = "completed",
                ["dropReason"] = null,
                ["dropDetail"] = null,
                ["forcedTruncation"] = false,
                ["pcmStartMs"] = start,
                ["pcmEndMs"] = end,
                ["pcmEndBasis"] = "server-sentence-end",
                ["commitTriggeredAtMs"] = commit,
                ["recognitionStartedAtMs"] = recognitionStarted,
                ["recognitionCompletedAtMs"] = recognitionCompleted,
                ["translationStartedAtMs"] = translationStarted,
                ["translationCompletedAtMs"] = translationCompleted,
                ["synthesisStartedAtMs"] = synthesisStarted,
                ["synthesisFirstFrameAtMs"] = synthesisFirstFrame,
                ["firstPlaybackFrameSubmittedAtMs"] = firstPlayback,
                ["endedAtMs"] = ended,
                ["sourceText"] = "第 " + (i + 1) + " 段原声",
                ["translatedText"] = "translated segment " + (i + 1),
                ["echoStrategy"] = null,
                ["durationMs"] = end - start,
                ["slEstMs"] = firstPlayback - end,
                ["commitToFirstFrameMs"] = firstPlayback - commit,
                ["tlEstMs"] = translationCompleted - end,
                ["asrFinalizeMs"] = recognitionCompleted - end,
                ["mtMs"] = translationCompleted - translationStarted,
                ["ttsFirstPacketMs"] = synthesisFirstFrame - translationCompleted,
                ["playStartMs"] = firstPlayback - synthesisFirstFrame,
                ["totalMs"] = ended - start,
                ["over4s"] = firstPlayback - end > 4000,
            });
        }

        var ttftaFirst = segments[0];
        var ttftaMs = ttftaFirst["firstPlaybackFrameSubmittedAtMs"]!.GetValue<int>() -
                      ttftaFirst["pcmStartMs"]!.GetValue<int>();

        var summary = new JsonObject
        {
            ["type"] = "summary",
            ["submittedSegments"] = completedCount,
            ["completedSegments"] = completedCount,
            ["droppedSegments"] = 0,
            ["dropBreakdown"] = new JsonObject(),
            ["metrics"] = new JsonObject
            {
                ["sl"] = Stats(sl, includeOver4s: true),
                ["cf"] = Stats(cf, includeOver4s: true),
                ["tl"] = Stats(tl, includeOver4s: true),
                ["ttfta"] = new JsonObject
                {
                    ["n"] = 1,
                    ["ms"] = ttftaMs,
                    ["segmentId"] = ttftaFirst["segmentId"]!.GetValue<string>(),
                },
                ["mt"] = Stats(mt),
                ["ttsFirstPacket"] = Stats(tts),
                ["playStart"] = Stats(play),
                ["asrFinalize"] = Stats(asr),
            },
            ["sampleCoverage"] = new JsonObject
            {
                ["sl"] = Coverage(sl.Count, completedCount),
                ["cf"] = Coverage(cf.Count, completedCount),
                ["tl"] = Coverage(tl.Count, completedCount),
                ["mt"] = Coverage(mt.Count, completedCount),
                ["ttsFirstPacket"] = Coverage(tts.Count, completedCount),
                ["playStart"] = Coverage(play.Count, completedCount),
                ["asrFinalize"] = Coverage(asr.Count, completedCount),
            },
            ["sufficiency"] = new JsonObject
            {
                ["sl"] = Sufficiency(completedCount),
                ["cf"] = Sufficiency(cf.Count),
                ["tl"] = Sufficiency(tl.Count),
                ["ttfta"] = Sufficiency(1),
                ["mt"] = Sufficiency(mt.Count),
                ["ttsFirstPacket"] = Sufficiency(tts.Count),
                ["playStart"] = Sufficiency(play.Count),
                ["asrFinalize"] = Sufficiency(asr.Count),
            },
            ["thresholdProfile"] = new JsonObject
            {
                ["id"] = "D-19-v1",
                ["metrics"] = new JsonObject
                {
                    ["sl"] = new JsonObject { ["p50ms"] = 1500, ["p95ms"] = 2500 },
                    ["ttfta"] = new JsonObject { ["p50ms"] = 3000, ["p95ms"] = 5000 },
                    ["cf"] = null,
                    ["tl"] = null,
                    ["mt"] = null,
                    ["ttsFirstPacket"] = null,
                    ["playStart"] = null,
                    ["asrFinalize"] = null,
                },
            },
            ["verdict"] = new JsonObject
            {
                ["sl"] = completedCount >= 30 ? "pass" : "insufficient-samples",
                ["cf"] = "not-adjudicated",
                ["tl"] = "not-adjudicated",
                ["ttfta"] = "insufficient-samples",
                ["mt"] = "not-adjudicated",
                ["ttsFirstPacket"] = "not-adjudicated",
                ["playStart"] = "not-adjudicated",
                ["asrFinalize"] = "not-adjudicated",
            },
        };

        var records = new List<JsonObject> { Session(sessionId) };
        records.AddRange(segments);
        records.Add(summary);
        return string.Join("\n", records.Select(record => record.ToJsonString(JsonOptions))) + "\n";
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private static JsonObject Session(string sessionId) => new()
    {
        ["type"] = "session",
        ["schema"] = 1,
        ["sessionId"] = sessionId,
        ["startedAt"] = "2026-12-29T12:00:00+08:00",
        ["clock"] = "session-monotonic",
        ["clockOrigin"] = "capture-start",
        ["app"] = new JsonObject
        {
            ["version"] = "0.0.0-acceptance",
            ["os"] = "Microsoft Windows 11 10.0.26300",
            ["arch"] = "X64",
        },
        ["inputSource"] = "system-loopback",
        ["captureDevice"] = "Speakers (Realtek Audio)",
        ["language"] = new JsonObject { ["source"] = "zh", ["target"] = "en" },
        ["config"] = new JsonObject
        {
            ["speak"] = true,
            ["maxSentenceSilenceMs"] = 700,
            ["maxUtteranceSeconds"] = 10,
            ["ttsConcurrency"] = 2,
            ["echoSuppression"] = true,
            ["ducking"] = "duck",
            ["model"] = new JsonObject
            {
                ["asr"] = "paraformer-realtime-v2",
                ["mt"] = "qwen-mt-plus",
                ["tts"] = "cosyvoice-v2",
            },
        },
    };

    private static JsonObject Coverage(int sample, int submitted) => new()
    {
        ["sample"] = sample,
        ["submitted"] = submitted,
        ["ratio"] = submitted == 0 ? null : (double)sample / submitted,
    };

    private static JsonObject Stats(List<int> values, bool includeOver4s = false)
    {
        var result = new JsonObject
        {
            ["n"] = values.Count,
            ["p50ms"] = Percentile(values, 0.5),
            ["p95ms"] = Percentile(values, 0.95),
            ["minMs"] = values.Min(),
            ["maxMs"] = values.Max(),
        };

        if (includeOver4s)
        {
            result["over4s"] = values.Count(value => value > 4000);
        }

        return result;
    }

    private static int Percentile(List<int> values, double proportion)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        var index = Math.Max(0, (int)Math.Ceiling(proportion * sorted.Length) - 1);
        return sorted[index];
    }

    private static string Sufficiency(int count) => count switch
    {
        >= 100 => "acceptance",
        >= 30 => "descriptive",
        _ => "insufficient",
    };
}
