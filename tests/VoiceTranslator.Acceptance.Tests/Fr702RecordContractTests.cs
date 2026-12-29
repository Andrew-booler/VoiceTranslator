using System.Text;
using System.Text.Json.Nodes;
using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-702 记录结构验收（契约 §4.3/§4.4 + §10 E-1/E-2/E-5/E-8/E-9/E-10）：
/// F702-2、F702-3、F702-4、F702-10 的追加判定。
/// 期望全部来自契约；被验收对象是 JSONL 产物，不读导出实现。
/// </summary>
public sealed class Fr702RecordContractTests
{
    [Fact]
    [Trait("contract", "F702-2")]
    public void F702_2_会话_段_汇总三类记录的字段与顺序符合契约()
    {
        var path = RepoPaths.TestData(ContractFixtures.Playback);
        var result = JsonlRunner.Run(path);
        result.AssertPass("F702-2 契约夹具应通过结构校验");

        var records = ContractFixtures.Records(File.ReadAllText(path, Encoding.UTF8));
        var session = records[0];
        Assert.Equal("session", session["type"]!.GetValue<string>());
        Assert.Equal(1, session["schema"]!.GetValue<int>());
        Assert.Equal("session-monotonic", session["clock"]!.GetValue<string>());
        Assert.Equal("capture-start", session["clockOrigin"]!.GetValue<string>());
        Assert.NotNull(session["sessionId"]);
        Assert.NotNull(session["config"]);

        var summary = records[^1];
        Assert.Equal("summary", summary["type"]!.GetValue<string>());
        var metricKeys = summary["metrics"]!.AsObject().Select(pair => pair.Key).OrderBy(key => key).ToArray();
        Assert.Equal(
            new[] { "asrFinalize", "cf", "mt", "playStart", "sl", "tl", "ttfta", "ttsFirstPacket" },
            metricKeys);

        var ids = records[1..^1].Select(record => record["segmentId"]!.GetValue<string>()).ToArray();
        Assert.Equal(ids.OrderBy(id => int.Parse(id.Split('-')[1])).ToArray(), ids);
    }

    [Fact]
    [Trait("contract", "E-10")]
    public void E10_summary_使用_metrics_八键与七键覆盖率()
    {
        var summary = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.Playback))[^1];
        Assert.Equal(8, summary["metrics"]!.AsObject().Count);
        Assert.Equal(7, summary["sampleCoverage"]!.AsObject().Count);
        Assert.Equal(8, summary["sufficiency"]!.AsObject().Count);
        Assert.Equal(8, summary["verdict"]!.AsObject().Count);
        Assert.Equal(8, summary["thresholdProfile"]!["metrics"]!.AsObject().Count);
        Assert.Equal("D-19-v1", summary["thresholdProfile"]!["id"]!.GetValue<string>());

        // E-10 迁移：旧键不得与 metrics 并存。
        foreach (var legacy in new[] { "slEst", "commitToFirstFrame", "tlEst", "stages", "ttfta" })
        {
            Assert.Null(summary[legacy]);
        }
    }

    [Fact]
    [Trait("contract", "E-10")]
    public void E10_出现旧键_slEst_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"metrics\":{", "\"slEst\":{\"n\":3},\"metrics\":{");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-MIGRATION", "E-10：只允许 metrics 八键结构，不得两套并存");
    }

    [Fact]
    [Trait("contract", "E-10")]
    public void E10_thresholdProfile_使用旧扁平键时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"metrics\":{\"sl\":{\"p50ms\":1500",
            "\"slP50Ms\":1500,\"metrics\":{\"sl\":{\"p50ms\":1500");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-MIGRATION", "E-10：thresholdProfile 只允许 id + metrics，旧扁平键 slP50Ms 不得保留");
    }

    [Fact]
    [Trait("contract", "E-1")]
    public void E1_文件名不是_sessionId_去_pid_的_stem_时判违规()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Write(
            "session-20261229-101501.latency.jsonl", ContractFixtures.Read(ContractFixtures.Playback));

        JsonlRunner.Run(path).AssertViolation("E-FILENAME", "E-1 R-1：文件名必须由 sessionId 去末尾 -<pid> 派生");
    }

    [Fact]
    [Trait("contract", "E-1")]
    public void E1_sessionId_末尾不是纯数字_pid_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "-4242", "-42x2");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-SESSION-ID", "E-1 R-2：sessionId 后缀必须是纯数字 pid");
    }

    [Fact]
    [Trait("contract", "E-2")]
    public void E2_缺少派生字段时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"playStartMs\":10,", string.Empty);
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-FIELD", "E-2：9 个派生字段是必出键（值可为 null，但不能缺键）");
    }

    [Fact]
    [Trait("contract", "F702-2")]
    public void F702_2_schema_不匹配时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"schema\":1", "\"schema\":2");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-SCHEMA", "schema 只允许 1（增字段不升版本）");
    }

    [Fact]
    [Trait("contract", "F702-2")]
    public void F702_2_segmentId_非单调递增时判违规()
    {
        using var workspace = new TempWorkspace();
        var lines = ContractFixtures.Read(ContractFixtures.Playback)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        (lines[2], lines[3]) = (lines[3], lines[2]);
        var path = workspace.Write(ContractFixtures.Playback, string.Join('\n', lines) + "\n");

        JsonlRunner.Run(path).AssertViolation("E-ORDER-SEGMENT", "F702-2 要求段行按 segmentId 递增");
    }

    [Fact]
    [Trait("contract", "F702-2")]
    public void F702_2_缺少_summary_行时判违规()
    {
        using var workspace = new TempWorkspace();
        var lines = ContractFixtures.Read(ContractFixtures.Playback)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var path = workspace.Write(ContractFixtures.Playback, string.Join('\n', lines[..^1]) + "\n");

        JsonlRunner.Run(path).AssertViolation("E-ORDER-RECORD", "最后一行为 summary（F702-2）");
    }

    [Fact]
    [Trait("contract", "F702-3")]
    public void F702_3_丢弃段的缺失打点为_null_且记录原因()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.Playback));
        result.AssertPass("F702-3 丢弃段夹具应通过");

        var dropped = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.Playback))
            .Single(record => record["state"]?.GetValue<string>() == "dropped");
        Assert.Equal("EchoSuppressed", dropped["dropReason"]!.GetValue<string>());
        Assert.NotNull(dropped["dropDetail"]);
        Assert.Null(dropped["firstPlaybackFrameSubmittedAtMs"]);
        Assert.Null(dropped["translationStartedAtMs"]);
        Assert.Null(dropped["slEstMs"]);
        Assert.Null(dropped["over4s"]); // E-2：slEstMs 为 null 时 over4s 必须是 null，不用 false 冒充
        Assert.False(dropped["forcedTruncation"]!.GetValue<bool>());
    }

    [Fact]
    [Trait("contract", "F702-3")]
    public void F702_3_用_0_代替_null_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"firstPlaybackFrameSubmittedAtMs\":null",
            "\"firstPlaybackFrameSubmittedAtMs\":0");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-NULL-ZERO", "契约 §4.4.2：缺失打点必须是 null，0 只允许首单元 pcmStartMs");
    }

    [Fact]
    [Trait("contract", "F702-3")]
    public void F702_3_dropReason_超出枚举取值域时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"dropReason\":\"EchoSuppressed\"",
            "\"dropReason\":\"UnknownReason\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-DROPREASON", "dropReason 必须是 SegmentDropReason 枚举名");
    }

    [Fact]
    [Trait("contract", "F702-4")]
    public void F702_4_不播报会话不产生_SL_样本且测量值为_null()
    {
        var path = RepoPaths.TestData(ContractFixtures.NonPlayback);
        var result = JsonlRunner.Run(path);
        result.AssertPass("F702-4 不播报夹具应通过");

        var metrics = result.Report!["recomputed"]!["metrics"]!;
        Assert.Equal(0, metrics["sl"]!["n"]!.GetValue<int>());
        Assert.Equal(2, metrics["tl"]!["n"]!.GetValue<int>());
        Assert.Equal(0, result.Report!["recomputed"]!["ttfta"]!["n"]!.GetValue<int>());

        var summary = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.NonPlayback))[^1];
        var sl = summary["metrics"]!["sl"]!;
        Assert.Equal(0, sl["n"]!.GetValue<int>());
        Assert.Null(sl["p50ms"]);
        Assert.Null(sl["p95ms"]);
        Assert.Null(sl["minMs"]);
        Assert.Null(sl["maxMs"]);
        Assert.Equal(0, sl["over4s"]!.GetValue<int>()); // 计数在 n=0 时是 0
        Assert.Equal("insufficient", summary["sufficiency"]!["sl"]!.GetValue<string>());
        Assert.Equal("insufficient-samples", summary["verdict"]!["sl"]!.GetValue<string>());
        Assert.All(
            ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.NonPlayback))
                .Where(record => record["type"]!.GetValue<string>() == "segment"),
            segment => Assert.Null(segment["firstPlaybackFrameSubmittedAtMs"]));
    }

    [Fact]
    [Trait("contract", "E-5")]
    public void E5_ducking_不是三值字符串时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"ducking\":\"duck\"", "\"ducking\":\"lower\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-CONFIG", "E-5：ducking 只允许 off/duck/mute 三个字符串值");
    }

    [Fact]
    [Trait("contract", "E-8")]
    public void E8_五种_pcmEndBasis_均可校验通过()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.Basis));
        result.AssertPass("E-8：五种 AudioOrigin→pcmEndBasis 映射都要能通过结构校验");

        var bases = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.Basis))
            .Where(record => record["type"]!.GetValue<string>() == "segment")
            .Select(record => record["pcmEndBasis"]!.GetValue<string>())
            .ToHashSet();
        Assert.Equal(
            new HashSet<string> { "server-sentence-end", "forced-truncation", "stop-flush", "split-share", "local-vad" },
            bases);
    }

    [Fact]
    [Trait("contract", "E-8")]
    public void E8_forcedTruncation_与_pcmEndBasis_不变式冲突时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"forcedTruncation\":true", "\"forcedTruncation\":false");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-ORIGIN", "E-8：forcedTruncation == (AudioOrigin != LocalVad && != ServerSentenceEnd)");
    }

    [Fact]
    [Trait("contract", "F702-9")]
    public void F702_9_pcmEndBasis_超出契约取值域时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"pcmEndBasis\":\"server-sentence-end\"",
            "\"pcmEndBasis\":\"local-energy\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-BASIS",
            "pcmEndBasis 只允许 server-sentence-end/forced-truncation/stop-flush/split-share/local-vad");
    }

    [Fact]
    [Trait("contract", "E-9")]
    public void E9_非回声段带_echoStrategy_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"echoStrategy\":null", "\"echoStrategy\":\"PlaybackWindow\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-ECHO", "E-9：echoStrategy 仅 EchoSuppressed 丢弃时非空，其余恒 null");
    }

    [Fact]
    [Trait("contract", "E-9")]
    public void E9_EchoSuppressed_段缺_echoStrategy_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"echoStrategy\":\"TextSimilarity\"", "\"echoStrategy\":null");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-ECHO", "E-9：EchoSuppressed 段必须带 PlaybackWindow/TextSimilarity");
    }

    [Fact]
    [Trait("contract", "F702-10")]
    public void F702_10_文件带_BOM_时判违规()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Write(
            ContractFixtures.Playback, ContractFixtures.Read(ContractFixtures.Playback), bom: true);

        JsonlRunner.Run(path).AssertViolation("E-BOM", "契约 §4.4.5 要求 UTF-8 无 BOM");
    }

    [Fact]
    [Trait("contract", "F702-10")]
    public void F702_10_CRLF_换行时判违规()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Write(
            ContractFixtures.Playback, ContractFixtures.Read(ContractFixtures.Playback), crlf: true);

        JsonlRunner.Run(path).AssertViolation("E-CRLF", "契约 §4.4.5 要求 LF 换行");
    }

    [Fact]
    [Trait("contract", "F702-10")]
    public void F702_10_出现密钥值时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"captureDevice\":\"Speakers (Realtek Audio)\"",
            "\"captureDevice\":\"sk-abcdefghijklmnopqrstuvwxyz012345\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-SECRET", "NFR-08/F702-10：导出不得含密钥值");
    }

    [Fact]
    [Trait("contract", "F702-10")]
    public void F702_10_出现用户绝对路径时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"captureDevice\":\"Speakers (Realtek Audio)\"",
            "\"captureDevice\":\"C:\\\\Users\\\\alice\\\\Music\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-PATH", "契约 §4.4.6：不含用户绝对路径");
    }
}
