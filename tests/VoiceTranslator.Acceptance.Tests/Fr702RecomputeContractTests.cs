using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-702 派生字段与统计的独立重算验收（契约 §4.5、§2.4、§2.5、F702-7/F702-9）。
/// 校验器忽略文件里的派生字段，一律由原始打点重算；用例只信重算结果。
/// </summary>
public sealed class Fr702RecomputeContractTests
{
    [Fact]
    [Trait("contract", "F702-9")]
    public void F702_9_从原始打点重算的_SL_CF_TTFTA_与手算一致()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.Playback));
        result.AssertPass("契约夹具应通过重算校验");

        var recomputed = result.Report!["recomputed"]!;
        var sl = recomputed["metrics"]!["sl"]!;
        Assert.Equal(3, sl["n"]!.GetValue<int>());
        Assert.Equal(1335, sl["p50ms"]!.GetValue<int>());
        Assert.Equal(1410, sl["p95ms"]!.GetValue<int>());
        Assert.Equal(1312, sl["minMs"]!.GetValue<int>());
        Assert.Equal(1410, sl["maxMs"]!.GetValue<int>());
        Assert.Equal(0, sl["over4s"]!.GetValue<int>());
        Assert.Equal(0.75, sl["coverage"]!.GetValue<double>(), 6);

        var cf = recomputed["metrics"]!["cf"]!;
        Assert.Equal(3, cf["n"]!.GetValue<int>());
        Assert.Equal(635, cf["p50ms"]!.GetValue<int>());
        Assert.Equal(710, cf["p95ms"]!.GetValue<int>());

        var tl = recomputed["metrics"]!["tl"]!;
        Assert.Equal(1005, tl["p50ms"]!.GetValue<int>());
        Assert.Equal(1050, tl["p95ms"]!.GetValue<int>());

        var ttfta = recomputed["ttfta"]!;
        Assert.Equal(1, ttfta["n"]!.GetValue<int>());
        Assert.Equal(2610, ttfta["ms"]!.GetValue<int>());
        Assert.Equal("u-000001", ttfta["segmentId"]!.GetValue<string>());

        Assert.Equal(1, recomputed["dropBreakdown"]!["EchoSuppressed"]!.GetValue<int>());
    }

    [Fact]
    [Trait("contract", "F702-9")]
    public void F702_9_派生字段被写死或算错时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"slEstMs\":1410", "\"slEstMs\":1400");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-DERIVED", "slEstMs 必须等于 firstPlaybackFrameSubmittedAtMs-pcmEndMs");
    }

    [Fact]
    [Trait("contract", "F702-9")]
    public void F702_9_summary_分位不是由原始打点重算时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"p50ms\":1335", "\"p50ms\":1300");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-STATS", "summary.slEst.p50ms 必须是原始打点的最近秩分位");
    }

    [Fact]
    [Trait("contract", "F702-9")]
    public void F702_9_TTFTA_取错段或算错时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback), "\"ms\":2610", "\"ms\":2500");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-TTFTA", "TTFTA=首个出声段.firstPlaybackFrameSubmittedAtMs-pcmStartMs");
    }

    [Fact]
    [Trait("rule", "coverage-90")]
    public void 覆盖率低于_90_且未并列丢弃原因时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"dropBreakdown\":{\"EchoSuppressed\":1}",
            "\"dropBreakdown\":{}");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-COVERAGE",
            "用户批准的规则：覆盖率 <90% 必须并列丢弃原因分布，否则可用丢弃难段把分位做好看");
    }

    [Fact]
    [Trait("rule", "coverage-90")]
    public void 覆盖率低于_90_时报告必须并列丢弃原因()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.Playback), json: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("EchoSuppressed", result.Stdout);
        Assert.Contains("75%", result.Stdout);
    }

    [Fact]
    [Trait("contract", "F702-7")]
    public void F702_7_TSV_首帧延迟与_JSONL_slEstMs_同源同值()
    {
        var jsonl = ContractFixtures.Read(ContractFixtures.Playback);
        using var workspace = new TempWorkspace();
        var jsonlPath = workspace.Write(ContractFixtures.Playback, jsonl);
        var tsvPath = workspace.Write("session-20261229-101500.tsv", ContractFixtures.TsvFromJsonl(jsonl));

        JsonlRunner.Run(jsonlPath, tsvPath).AssertPass("F702-7：同一会话两份文件逐段相等");
    }

    [Fact]
    [Trait("contract", "F702-7")]
    public void F702_7_TSV_与_JSONL_数值不一致时判违规()
    {
        var jsonl = ContractFixtures.Read(ContractFixtures.Playback);
        using var workspace = new TempWorkspace();
        var jsonlPath = workspace.Write(ContractFixtures.Playback, jsonl);
        var tsv = ContractFixtures.ReplaceFirst(ContractFixtures.TsvFromJsonl(jsonl), "\t1335", "\t1300");
        var tsvPath = workspace.Write("session-20261229-101500.tsv", tsv);

        JsonlRunner.Run(jsonlPath, tsvPath).AssertViolation(
            "E-TSV", "F702-7 要求 TSV 与 JSONL 由同一纯函数产生、逐段相等");
    }
}
