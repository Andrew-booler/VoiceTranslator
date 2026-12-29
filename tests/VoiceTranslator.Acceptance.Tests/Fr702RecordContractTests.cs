using System.Text;
using System.Text.Json.Nodes;
using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-702 记录结构验收（契约 §4.2/§4.3/§4.4）：F702-2、F702-3、F702-4、F702-10。
/// 期望全部来自契约，不读 SessionLatencyExport 实现。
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
        Assert.Equal("summary", records[^1]["type"]!.GetValue<string>());

        var ids = records[1..^1]
            .Select(record => record["segmentId"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(ids.OrderBy(id => int.Parse(id.Split('-')[1])).ToArray(), ids);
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
    public void F702_4_不播报会话不产生_SL_样本但保留_TL_est()
    {
        var path = RepoPaths.TestData(ContractFixtures.NonPlayback);
        var result = JsonlRunner.Run(path);
        result.AssertPass("F702-4 不播报夹具应通过");

        var metrics = result.Report!["recomputed"]!["metrics"]!;
        Assert.Equal(0, metrics["sl"]!["n"]!.GetValue<int>());
        Assert.Equal(2, metrics["tl"]!["n"]!.GetValue<int>());
        Assert.Equal(0, result.Report!["recomputed"]!["ttfta"]!["n"]!.GetValue<int>());

        var records = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.NonPlayback));
        var summary = records[^1];
        Assert.Equal(0, summary["slEst"]!["n"]!.GetValue<int>());
        Assert.Equal("insufficient", summary["sufficiency"]!["sl"]!.GetValue<string>());
        Assert.Equal("insufficient-samples", summary["verdict"]!["sl"]!.GetValue<string>());
        Assert.All(
            records.Where(record => record["type"]!.GetValue<string>() == "segment"),
            segment => Assert.Null(segment["firstPlaybackFrameSubmittedAtMs"]));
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
    [Trait("contract", "F702-10")]
    public void F702_10_文件带_BOM_时判违规()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Write(ContractFixtures.Playback, ContractFixtures.Read(ContractFixtures.Playback), bom: true);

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
