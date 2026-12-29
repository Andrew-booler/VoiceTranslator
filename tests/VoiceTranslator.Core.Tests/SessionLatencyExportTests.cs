using System.Text;
using System.Text.Json;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// FR-702 按段阶段耗时导出（JSONL）的契约断言（含 §10 勘误 E-1～E-11）：
/// 记录结构、空值语义、样本充分度三态、判定顺序、与 TSV 同值、派生量可重算、编码与不含敏感内容。
/// </summary>
public sealed class SessionLatencyExportTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 29, 10, 30, 0, TimeSpan.FromHours(8));

    private const string SessionId = "session-20261229-103000-4242";

    private static readonly string[] MetricKeys =
    {
        "sl", "cf", "tl", "ttfta", "mt", "ttsFirstPacket", "playStart", "asrFinalize",
    };

    private static readonly string[] SegmentMetricKeys =
    {
        "sl", "cf", "tl", "mt", "ttsFirstPacket", "playStart", "asrFinalize",
    };

    private static readonly string[] DerivedKeys =
    {
        "slEstMs", "commitToFirstFrameMs", "tlEstMs", "asrFinalizeMs", "mtMs",
        "ttsFirstPacketMs", "playStartMs", "totalMs", "over4s",
    };

    [Fact]
    public void Jsonl_Starts_With_Session_Then_Segments_By_Id_Then_Summary()
    {
        var segments = new[]
        {
            Completed("u-000002", pcmEndMs: 5000, commitMs: 5200, playbackMs: 6000),
            Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: 3000),
        };

        var jsonl = SessionLatencyExport.BuildJsonl(Metadata(), segments, submittedSegments: 2);
        var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain('\r', jsonl);

        using var session = JsonDocument.Parse(lines[0]);
        var sessionRoot = session.RootElement;
        Assert.Equal("session", sessionRoot.GetProperty("type").GetString());
        Assert.Equal(1, sessionRoot.GetProperty("schema").GetInt32());
        Assert.Equal(SessionId, sessionRoot.GetProperty("sessionId").GetString());
        Assert.Equal("session-monotonic", sessionRoot.GetProperty("clock").GetString());
        Assert.Equal("capture-start", sessionRoot.GetProperty("clockOrigin").GetString());
        Assert.Equal("2026-12-29T10:30:00+08:00", sessionRoot.GetProperty("startedAt").GetString());
        Assert.True(sessionRoot.GetProperty("config").GetProperty("speak").GetBoolean());
        Assert.Equal(400, sessionRoot.GetProperty("config").GetProperty("maxSentenceSilenceMs").GetInt32());
        Assert.Equal("off", sessionRoot.GetProperty("config").GetProperty("ducking").GetString());
        Assert.Equal("zh", sessionRoot.GetProperty("language").GetProperty("target").GetString());

        var ids = new List<string>();
        for (var index = 1; index < lines.Length - 1; index++)
        {
            using var segment = JsonDocument.Parse(lines[index]);
            Assert.Equal("segment", segment.RootElement.GetProperty("type").GetString());
            ids.Add(segment.RootElement.GetProperty("segmentId").GetString()!);
        }

        Assert.Equal(new[] { "u-000001", "u-000002" }, ids);

        using var summary = JsonDocument.Parse(lines[^1]);
        var root = summary.RootElement;
        Assert.Equal("summary", root.GetProperty("type").GetString());
        Assert.Equal(1, root.GetProperty("metrics").GetProperty("ttfta").GetProperty("n").GetInt32());
        Assert.Equal("u-000001", root.GetProperty("metrics").GetProperty("ttfta").GetProperty("segmentId").GetString());
        Assert.Equal(2000, root.GetProperty("metrics").GetProperty("ttfta").GetProperty("ms").GetInt32());
    }

    [Fact]
    public void Session_File_Stem_Follows_SessionId_And_Pairs_With_Tsv()
    {
        const string sessionId = "session-20261229-140355-12345";

        Assert.Equal("session-20261229-140355", SessionLatencyExport.SessionFileStem(sessionId));
        Assert.Equal("session-20261229-140355.latency.jsonl", SessionLatencyExport.FileNameFor(sessionId));
        Assert.Equal("session-20261229-140355.tsv", SessionLatencyExport.TsvFileNameFor(sessionId));

        // R-2：内容里的 sessionId 必须以前缀 + 纯数字组成，只做前缀匹配不算通过。
        var stem = SessionLatencyExport.SessionFileStem(sessionId);
        Assert.StartsWith(stem + "-", sessionId, StringComparison.Ordinal);
        Assert.True(sessionId[(stem.Length + 1)..].All(char.IsAsciiDigit));

        Assert.Throws<ArgumentException>(() => SessionLatencyExport.SessionFileStem("session-20261229-140355-abc"));
        Assert.Throws<ArgumentException>(() => SessionLatencyExport.SessionFileStem(" "));
    }

    [Fact]
    public void Dropped_Segment_Keeps_Reason_And_Missing_Points_As_Null_Not_Zero()
    {
        var dropped = new Segment("u-000001", Language.En, TimeSpan.FromMilliseconds(0), TimeSpan.FromMilliseconds(1500));
        dropped.Advance(SegmentState.Recognizing, TimeSpan.FromMilliseconds(1500));
        dropped.Drop(SegmentDropReason.EchoSuppressed, TimeSpan.FromMilliseconds(1700), "回声抑制命中（策略①播放时间窗）");
        dropped.MarkEchoStrategy(EchoSuppressionStrategy.PlaybackWindow);

        var line = SessionLatencyExport.BuildSegmentLine(SessionId, SegmentTiming.FromSegment(dropped));
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        Assert.Equal("dropped", root.GetProperty("state").GetString());
        Assert.Equal("EchoSuppressed", root.GetProperty("dropReason").GetString());
        Assert.Equal("回声抑制命中（策略①播放时间窗）", root.GetProperty("dropDetail").GetString());
        Assert.Equal("PlaybackWindow", root.GetProperty("echoStrategy").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("translationStartedAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("firstPlaybackFrameSubmittedAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("slEstMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("over4s").ValueKind); // E-2：真值不可判定时 null，不用 false
        Assert.Equal(0, root.GetProperty("pcmStartMs").GetInt32()); // 0 是合法值，不是「没有打点」
        Assert.Null(SegmentTiming.FromSegment(dropped).Over4s);
    }

    [Fact]
    public void Echo_Strategy_Is_Only_Writable_On_Echo_Dropped_Segment()
    {
        var segment = new Segment("u-000001", Language.En, TimeSpan.FromMilliseconds(0), TimeSpan.FromMilliseconds(1500));
        segment.Advance(SegmentState.Recognizing, TimeSpan.FromMilliseconds(1500));

        // 非回声丢弃：不允许写
        segment.Drop(SegmentDropReason.EmptyText, TimeSpan.FromMilliseconds(1600));
        Assert.Throws<InvalidOperationException>(() => segment.MarkEchoStrategy(EchoSuppressionStrategy.TextSimilarity));

        var echoed = new Segment("u-000002", Language.En, TimeSpan.FromMilliseconds(0), TimeSpan.FromMilliseconds(1500));
        echoed.Advance(SegmentState.Recognizing, TimeSpan.FromMilliseconds(1500));
        echoed.Drop(SegmentDropReason.EchoSuppressed, TimeSpan.FromMilliseconds(1600));
        echoed.MarkEchoStrategy(EchoSuppressionStrategy.TextSimilarity);

        Assert.Equal(EchoSuppressionStrategy.TextSimilarity, echoed.EchoStrategy);
        Assert.Throws<InvalidOperationException>(() => echoed.MarkEchoStrategy(EchoSuppressionStrategy.PlaybackWindow));
        Assert.Equal("TextSimilarity", SegmentTiming.FromSegment(echoed).EchoStrategy);
    }

    [Fact]
    public void PcmEndBasis_Maps_Only_From_AudioOrigin_And_Keeps_Forced_Invariant()
    {
        var expected = new (SegmentAudioOrigin Origin, string Basis, bool Forced)[]
        {
            (SegmentAudioOrigin.LocalVad, "local-vad", false),
            (SegmentAudioOrigin.ServerSentenceEnd, "server-sentence-end", false),
            (SegmentAudioOrigin.ForcedTruncation, "forced-truncation", true),
            (SegmentAudioOrigin.StopFlush, "stop-flush", true),
            (SegmentAudioOrigin.SplitShare, "split-share", true),
        };

        foreach (var (origin, basis, forced) in expected)
        {
            var segment = new Segment(
                "u-000001",
                Language.En,
                TimeSpan.FromMilliseconds(0),
                TimeSpan.FromMilliseconds(1000),
                TimeSpan.FromMilliseconds(1100),
                forcedTruncation: forced,
                audioOrigin: origin);

            Assert.Equal(origin, segment.AudioOrigin);
            Assert.Equal(basis, SegmentTiming.DescribePcmEndBasis(segment));
            // 不变式（E-8）：ForcedTruncation 由 AudioOrigin 唯一决定。
            Assert.Equal(
                segment.AudioOrigin is not SegmentAudioOrigin.LocalVad
                    and not SegmentAudioOrigin.ServerSentenceEnd,
                segment.ForcedTruncation);
        }

        // 旧构造点只传 forcedTruncation=true：来源按强制截断处理，行为不变。
        var legacy = new Segment(
            "u-000009",
            Language.En,
            TimeSpan.FromMilliseconds(0),
            TimeSpan.FromMilliseconds(1000),
            forcedTruncation: true);
        Assert.Equal(SegmentAudioOrigin.ForcedTruncation, legacy.AudioOrigin);
        Assert.True(legacy.ForcedTruncation);
    }

    [Fact]
    public void Silent_Mode_Has_No_Sl_Samples_But_Has_Tl_And_Insufficient_Sufficiency()
    {
        var segment = Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: null);
        var jsonl = SessionLatencyExport.BuildJsonl(Metadata(speak: false), new[] { segment }, submittedSegments: 1);
        var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        using var segmentLine = JsonDocument.Parse(lines[1]);
        Assert.Equal(JsonValueKind.Null, segmentLine.RootElement.GetProperty("firstPlaybackFrameSubmittedAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, segmentLine.RootElement.GetProperty("slEstMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, segmentLine.RootElement.GetProperty("over4s").ValueKind);
        Assert.Equal(200, segmentLine.RootElement.GetProperty("tlEstMs").GetInt32());
        Assert.Equal(JsonValueKind.Null, segmentLine.RootElement.GetProperty("commitToFirstFrameMs").ValueKind);

        using var summary = JsonDocument.Parse(lines[^1]);
        var root = summary.RootElement;
        var sl = root.GetProperty("metrics").GetProperty("sl");
        Assert.Equal(0, sl.GetProperty("n").GetInt32());
        Assert.Equal(JsonValueKind.Null, sl.GetProperty("p50ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, sl.GetProperty("p95ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, sl.GetProperty("minMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, sl.GetProperty("maxMs").ValueKind);
        Assert.Equal(0, sl.GetProperty("over4s").GetInt32());

        Assert.Equal("insufficient", root.GetProperty("sufficiency").GetProperty("sl").GetString());
        Assert.Equal("insufficient-samples", root.GetProperty("verdict").GetProperty("sl").GetString());
        Assert.Equal(1, root.GetProperty("metrics").GetProperty("tl").GetProperty("n").GetInt32());
        Assert.Equal(0, root.GetProperty("metrics").GetProperty("ttfta").GetProperty("n").GetInt32());

        var coverage = root.GetProperty("sampleCoverage").GetProperty("sl");
        Assert.Equal(0, coverage.GetProperty("sample").GetInt32());
        Assert.Equal(1, coverage.GetProperty("submitted").GetInt32()); // E-4：分母是 submittedSegments
        Assert.Equal(0, coverage.GetProperty("ratio").GetDouble());
    }

    [Fact]
    public void Summary_Uses_Eight_Metric_Keys_And_Seven_Segment_Coverage_Keys()
    {
        var segments = new[] { Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: 3000) };
        var line = SessionLatencyExport.BuildSummaryLine(
            SessionLatencyExport.Summarize(
                SessionLatencyExport.ProjectSegments(segments),
                submittedSegments: 1));
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        foreach (var key in MetricKeys)
        {
            Assert.True(root.GetProperty("metrics").TryGetProperty(key, out _), $"metrics 缺 {key}");
            Assert.True(root.GetProperty("sufficiency").TryGetProperty(key, out _), $"sufficiency 缺 {key}");
            Assert.True(root.GetProperty("verdict").TryGetProperty(key, out _), $"verdict 缺 {key}");
            Assert.True(
                root.GetProperty("thresholdProfile").GetProperty("metrics").TryGetProperty(key, out _),
                $"thresholdProfile.metrics 缺 {key}");
        }

        foreach (var key in SegmentMetricKeys)
        {
            Assert.True(root.GetProperty("sampleCoverage").TryGetProperty(key, out _), $"sampleCoverage 缺 {key}");
        }

        // ttfta 不入 sampleCoverage（会话级覆盖率无信息量）。
        Assert.False(root.GetProperty("sampleCoverage").TryGetProperty("ttfta", out _));

        // 旧键名不得并存（E-10 第 6 条）。
        Assert.False(root.TryGetProperty("slEst", out _));
        Assert.False(root.TryGetProperty("commitToFirstFrame", out _));
        Assert.False(root.TryGetProperty("tlEst", out _));
        Assert.False(root.TryGetProperty("stages", out _));
        Assert.False(root.GetProperty("thresholdProfile").TryGetProperty("slP50Ms", out _));
    }

    [Theory]
    [InlineData(1, "insufficient", "insufficient-samples")]
    [InlineData(35, "descriptive", "pass")]
    [InlineData(120, "acceptance", "pass")]
    public void Sufficiency_And_Verdict_Use_Only_The_Defined_States(int count, string sufficiency, string verdict)
    {
        var segments = Enumerable.Range(1, count)
            .Select(index => Completed($"u-{index:D6}", pcmEndMs: 1000 * index, commitMs: 1000 * index + 100, playbackMs: 1000 * index + 1000))
            .ToArray();

        var summary = SessionLatencyExport.Summarize(
            SessionLatencyExport.ProjectSegments(segments),
            submittedSegments: count);

        Assert.Equal(sufficiency, summary.Sufficiency[SessionLatencyExport.KeySl]);
        Assert.Equal(verdict, summary.Verdict[SessionLatencyExport.KeySl]);
        Assert.Equal(count, summary.Sl.N);

        var allowedSufficiency = new[]
        {
            SessionLatencyExport.SufficiencyAcceptance,
            SessionLatencyExport.SufficiencyDescriptive,
            SessionLatencyExport.SufficiencyInsufficient,
        };
        var allowedVerdict = new[]
        {
            SessionLatencyExport.VerdictPass,
            SessionLatencyExport.VerdictFail,
            SessionLatencyExport.VerdictInsufficientSamples,
            SessionLatencyExport.VerdictNotAdjudicated,
        };
        Assert.All(summary.Sufficiency.Values, value => Assert.Contains(value, allowedSufficiency));
        Assert.All(summary.Verdict.Values, value => Assert.Contains(value, allowedVerdict));

        if (count == 1)
        {
            Assert.Null(summary.Sl.P50Ms);
            Assert.Equal(0, summary.Sl.Over4s);
        }
        else
        {
            Assert.NotNull(summary.Sl.P50Ms);
        }
    }

    [Fact]
    public void Verdict_Fails_When_Sl_P95_Exceeds_Threshold()
    {
        // 120 段里 12 段 SL=3000ms（P95 落在超门槛的样本上），其余 1000ms。
        var segments = Enumerable.Range(1, 120)
            .Select(index =>
            {
                var sl = index > 108 ? 3000 : 1000;
                var pcmEnd = 1000 * index;
                return Completed($"u-{index:D6}", pcmEndMs: pcmEnd, commitMs: pcmEnd + 100, playbackMs: pcmEnd + sl);
            })
            .ToArray();

        var summary = SessionLatencyExport.Summarize(
            SessionLatencyExport.ProjectSegments(segments),
            submittedSegments: 120);

        Assert.Equal(SessionLatencyExport.SufficiencyAcceptance, summary.Sufficiency[SessionLatencyExport.KeySl]);
        Assert.Equal(2500, summary.ThresholdProfile.ThresholdFor(SessionLatencyExport.KeySl)!.P95Ms);
        Assert.Equal(SessionLatencyExport.VerdictFail, summary.Verdict[SessionLatencyExport.KeySl]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(35)]
    [InlineData(120)]
    public void Cf_Is_Not_Adjudicated_At_Any_Sample_Size(int count)
    {
        var segments = Enumerable.Range(1, count)
            .Select(index => Completed($"u-{index:D6}", pcmEndMs: 1000 * index, commitMs: 1000 * index + 100, playbackMs: 1000 * index + 1000))
            .ToArray();

        var summary = SessionLatencyExport.Summarize(
            SessionLatencyExport.ProjectSegments(segments),
            submittedSegments: count);

        Assert.Equal(count, summary.Cf.N);
        // E-3：无门槛优先于样本不足 —— CF 恒为 not-adjudicated，不写 insufficient-samples。
        Assert.Equal(SessionLatencyExport.VerdictNotAdjudicated, summary.Verdict[SessionLatencyExport.KeyCf]);
        Assert.Null(summary.ThresholdProfile.ThresholdFor(SessionLatencyExport.KeyCf));
        Assert.Equal(
            count switch
            {
                < SessionLatencyExport.DescriptiveSampleCount => SessionLatencyExport.SufficiencyInsufficient,
                < SessionLatencyExport.AcceptanceSampleCount => SessionLatencyExport.SufficiencyDescriptive,
                _ => SessionLatencyExport.SufficiencyAcceptance,
            },
            summary.Sufficiency[SessionLatencyExport.KeyCf]);
    }

    [Fact]
    public void Ttfta_Uses_Session_Level_Thresholds_And_Single_Sample()
    {
        var segments = new[]
        {
            Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: null),
            Completed("u-000002", pcmEndMs: 4000, commitMs: 4200, playbackMs: 5000),
        };

        var summary = SessionLatencyExport.Summarize(
            SessionLatencyExport.ProjectSegments(segments),
            submittedSegments: 2);

        Assert.Equal(1, summary.Ttfta.N);
        Assert.Equal("u-000002", summary.Ttfta.SegmentId);
        Assert.Equal(2000, summary.Ttfta.Ms); // 5000 − 3000（pcmStart = pcmEnd − 1000）
        Assert.Equal(SessionLatencyExport.SufficiencyInsufficient, summary.Sufficiency[SessionLatencyExport.KeyTtfta]);
        // 会话级门槛存在，但 n=1 < 100 会话 → insufficient-samples（不是 not-adjudicated）。
        Assert.Equal(SessionLatencyExport.VerdictInsufficientSamples, summary.Verdict[SessionLatencyExport.KeyTtfta]);
    }

    [Fact]
    public void Tsv_Latency_Column_Equals_Jsonl_SlEst_Per_Segment()
    {
        // 打点带小数毫秒：两份文件仍必须逐段相等（同一纯函数、两次舍入也不会差 1ms）。
        var segment = new Segment(
            "u-000001",
            Language.En,
            TimeSpan.FromMilliseconds(1000.4),
            TimeSpan.FromMilliseconds(2500.6),
            TimeSpan.FromMilliseconds(2700.2));
        segment.Advance(SegmentState.Recognizing, TimeSpan.FromMilliseconds(2500.6));
        segment.Advance(SegmentState.Recognized, TimeSpan.FromMilliseconds(2500.6));
        segment.SetSourceText("hello");
        segment.Advance(SegmentState.Translating, TimeSpan.FromMilliseconds(2700.2));
        segment.Advance(SegmentState.Translated, TimeSpan.FromMilliseconds(3000.4));
        segment.SetTranslatedText("你好");
        segment.Advance(SegmentState.Synthesizing, TimeSpan.FromMilliseconds(3000.4));
        segment.MarkSynthesisFirstFrame(TimeSpan.FromMilliseconds(3150.5));
        segment.Advance(SegmentState.Playing, TimeSpan.FromMilliseconds(3300.4));
        segment.Advance(SegmentState.Completed, TimeSpan.FromMilliseconds(3400.6));

        var jsonl = SessionLatencyExport.BuildJsonl(Metadata(), new[] { segment }, submittedSegments: 1);
        var segmentLine = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        using var document = JsonDocument.Parse(segmentLine);
        var slEstMs = document.RootElement.GetProperty("slEstMs").GetInt32();

        var tsv = SessionRecordFormatter.ToTsv(
            new SessionRecordMetadata(StartedAt, "系统混音（WASAPI Loopback）", "en", "扬声器 (Realtek(R) Audio)"),
            new[]
            {
                new SegmentSummary(
                    segment.Id,
                    segment.State,
                    segment.SourceText,
                    segment.TranslatedText,
                    segment.DropReason,
                    segment.DropDetail,
                    segment.Latency,
                    segment.PcmStart,
                    segment.PcmEnd),
            });
        var row = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last(line => !line.StartsWith('#'));

        Assert.Equal(slEstMs.ToString(), row.Split('\t')[7]);
        Assert.Equal(799, slEstMs); // 3300.4 → 3300，2500.6 → 2501
    }

    [Fact]
    public void Derived_Fields_Are_Always_Present_And_Can_Be_Recomputed_From_Raw_Points()
    {
        var segments = new[]
        {
            Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: 3000),
            Completed("u-000002", pcmEndMs: 5000, commitMs: null, playbackMs: 5800),
            Completed("u-000003", pcmEndMs: 9000, commitMs: 9300, playbackMs: null, origin: SegmentAudioOrigin.StopFlush),
        };

        var jsonl = SessionLatencyExport.BuildJsonl(Metadata(), segments, submittedSegments: 3);
        foreach (var line in jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "segment")
            {
                continue;
            }

            // E-2：9 个派生键必须全部出现（值可为 null）。
            foreach (var key in DerivedKeys)
            {
                Assert.True(root.TryGetProperty(key, out _), $"segment 记录缺派生键 {key}");
            }

            int? Raw(string name) => root.GetProperty(name).ValueKind == JsonValueKind.Number
                ? root.GetProperty(name).GetInt32()
                : null;

            var pcmEnd = Raw("pcmEndMs");
            var submitted = Raw("firstPlaybackFrameSubmittedAtMs");
            var commit = Raw("commitTriggeredAtMs");
            var translated = Raw("translationCompletedAtMs");
            var translationStarted = Raw("translationStartedAtMs");
            var recognitionCompleted = Raw("recognitionCompletedAtMs");
            var synthesisFirstFrame = Raw("synthesisFirstFrameAtMs");
            var ended = Raw("endedAtMs");
            var pcmStart = Raw("pcmStartMs");

            Assert.Equal(submitted - pcmEnd, Raw("slEstMs"));
            Assert.Equal(submitted is null || commit is null ? null : submitted - commit, Raw("commitToFirstFrameMs"));
            Assert.Equal(translated - pcmEnd, Raw("tlEstMs"));
            Assert.Equal(recognitionCompleted - pcmEnd, Raw("asrFinalizeMs"));
            Assert.Equal(translated is null || translationStarted is null ? null : translated - translationStarted, Raw("mtMs"));
            Assert.Equal(synthesisFirstFrame is null || translated is null ? null : synthesisFirstFrame - translated, Raw("ttsFirstPacketMs"));
            Assert.Equal(submitted is null || synthesisFirstFrame is null ? null : submitted - synthesisFirstFrame, Raw("playStartMs"));
            Assert.Equal(ended - pcmStart, Raw("totalMs"));

            var over4s = root.GetProperty("over4s");
            if (Raw("slEstMs") is { } slEst)
            {
                Assert.Equal(slEst > 4000, over4s.GetBoolean());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, over4s.ValueKind);
            }
        }
    }

    [Fact]
    public void File_Is_Utf8_Without_Bom_And_Carries_No_Secrets_Or_User_Paths()
    {
        var segment = Completed("u-000001", pcmEndMs: 2000, commitMs: 2200, playbackMs: 3000);
        var jsonl = SessionLatencyExport.BuildJsonl(Metadata(), new[] { segment }, submittedSegments: 1);

        var path = Path.Combine(Path.GetTempPath(), $"vt-latency-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllText(path, jsonl, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var bytes = File.ReadAllBytes(path);

            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal((byte)'{', bytes[0]);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.Equal(jsonl, File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            File.Delete(path);
        }

        Assert.DoesNotContain("apiKey", jsonl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-", jsonl, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users", jsonl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/", jsonl, StringComparison.Ordinal);
    }

    private static LatencyExportMetadata Metadata(bool speak = true) => new(
        SessionId,
        StartedAt,
        "系统混音（WASAPI Loopback）",
        "扬声器 (Realtek(R) Audio)",
        "en",
        "zh",
        new LatencyExportConfig(speak, 400, 10, 1, true, "off", "aliyun", "qwen-mt-flash", "qwen-audio-3.1-tts-flash"),
        "1.0.0-test",
        "Linux 6.0",
        "X64");

    /// <summary>造一个 Completed 段：SL = playbackMs − pcmEndMs；playbackMs 为 null 即不播报路径。</summary>
    private static Segment Completed(
        string id,
        int pcmEndMs,
        int? commitMs,
        int? playbackMs,
        SegmentAudioOrigin origin = SegmentAudioOrigin.ServerSentenceEnd)
    {
        var segment = new Segment(
            id,
            Language.En,
            TimeSpan.FromMilliseconds(pcmEndMs - 1000),
            TimeSpan.FromMilliseconds(pcmEndMs),
            commitMs is { } commit ? TimeSpan.FromMilliseconds(commit) : null,
            forcedTruncation: origin is not SegmentAudioOrigin.LocalVad
                and not SegmentAudioOrigin.ServerSentenceEnd,
            audioOrigin: origin);

        var translationEnd = pcmEndMs + 200;
        segment.Advance(SegmentState.Recognizing, TimeSpan.FromMilliseconds(pcmEndMs));
        segment.Advance(SegmentState.Recognized, TimeSpan.FromMilliseconds(pcmEndMs));
        segment.SetSourceText("hello");
        segment.Advance(SegmentState.Translating, TimeSpan.FromMilliseconds(translationEnd - 100));
        segment.Advance(SegmentState.Translated, TimeSpan.FromMilliseconds(translationEnd));
        segment.SetTranslatedText("你好");

        if (playbackMs is { } playback)
        {
            segment.Advance(SegmentState.Synthesizing, TimeSpan.FromMilliseconds(translationEnd));
            segment.MarkSynthesisFirstFrame(TimeSpan.FromMilliseconds(playback - 50));
            segment.Advance(SegmentState.Playing, TimeSpan.FromMilliseconds(playback));
            segment.Advance(SegmentState.Completed, TimeSpan.FromMilliseconds(playback + 100));
        }
        else
        {
            segment.Advance(SegmentState.Completed, TimeSpan.FromMilliseconds(translationEnd + 10));
        }

        return segment;
    }
}
