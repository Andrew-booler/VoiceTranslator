using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-702 派生字段、统计与判定的独立重算验收
/// （契约 §4.5、§2.4、§2.5 + §10 E-3/E-4/E-6；F702-7/F702-9）。
/// 校验器忽略文件里的派生字段与 summary，一律由原始打点重算。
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

        JsonlRunner.Run(path).AssertViolation("E-STATS", "metrics.sl.p50ms 必须是原始打点的最近秩分位");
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
            "E-STATS", "metrics.ttfta.ms=首个出声段.firstPlaybackFrameSubmittedAtMs-pcmStartMs");
    }

    [Fact]
    [Trait("contract", "E-3")]
    public void E3_verdict_按真值表_无门槛恒_not_adjudicated()
    {
        var summary = ContractFixtures.Records(ContractFixtures.Read(ContractFixtures.Playback))[^1];
        var verdict = summary["verdict"]!;

        // 有门槛：段级 n=3 <30 → insufficient-samples；TTFTA 会话级 n=1 <100 → insufficient-samples。
        Assert.Equal("insufficient-samples", verdict["sl"]!.GetValue<string>());
        Assert.Equal("insufficient-samples", verdict["ttfta"]!.GetValue<string>());
        // 无门槛：CF/TL/四个阶段 → not-adjudicated（不是 insufficient-samples）。
        foreach (var key in new[] { "cf", "tl", "mt", "ttsFirstPacket", "playStart", "asrFinalize" })
        {
            Assert.Equal("not-adjudicated", verdict[key]!.GetValue<string>());
        }
    }

    [Fact]
    [Trait("contract", "E-3")]
    public void E3_无门槛指标写_insufficient_samples_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"cf\":\"not-adjudicated\"",
            "\"cf\":\"insufficient-samples\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-VERDICT", "E-3：无门槛优先于样本不足，CF 在任何 n 下都是 not-adjudicated");
    }

    [Fact]
    [Trait("contract", "E-3")]
    public void E3_有门槛但样本不足时写_pass_判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.Playback),
            "\"sl\":\"insufficient-samples\"",
            "\"sl\":\"pass\"");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-VERDICT", "E-3：n<30 的有门槛指标不得判 pass/fail");
    }

    [Fact]
    [Trait("contract", "E-4")]
    public void E4_覆盖率分母改为完成段时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceAll(
            ContractFixtures.Read(ContractFixtures.Playback), "\"submitted\":4", "\"submitted\":3");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-COVERAGE", "E-4：submitted 必须等于 submittedSegments（4），不能用 completedSegments（3）");
    }

    [Fact]
    [Trait("contract", "E-4")]
    public void E4_ratio_与_sample除以submitted_不一致时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceAll(
            ContractFixtures.Read(ContractFixtures.Playback), "\"ratio\":0.75", "\"ratio\":0.5");
        var path = workspace.Write(ContractFixtures.Playback, mutated);

        JsonlRunner.Run(path).AssertViolation("E-COVERAGE", "E-4：ratio 必须等于 sample/submitted");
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
            "D-19/E-4：覆盖率 <90% 且有丢弃段时必须并列丢弃原因分布");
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
    [Trait("contract", "E-6")]
    public void E6_n等于0_写_null_而_n大于0_的_0ms_是合法测量值()
    {
        var zeroMeasurement = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.Basis));
        zeroMeasurement.AssertPass("E-6：0ms 是合法测量值，不能被当成缺失");
        Assert.Equal(0, zeroMeasurement.Report!["recomputed"]!["metrics"]!["mt"]!["minMs"]!.GetValue<int>());

        var noSamples = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.NonPlayback));
        noSamples.AssertPass("E-6：n=0 时测量值必须是 null");
        Assert.Null(noSamples.Report!["recomputed"]!["metrics"]!["sl"]!["p50ms"]);
    }

    [Fact]
    [Trait("contract", "C-3")]
    public void C3_无丢弃但可产样指标缺打点时_F702_判_FAIL()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.CoverageDefect));

        result.AssertViolation(
            "E-COVERAGE-C3",
            "C-3：droppedSegments=0、指标在本模式可产样、ratio<0.9 → 只能是打点缺失，F702 必须 FAIL");
        Assert.Empty(result.Report!["coverage"]!["c1"]!.AsArray());
        var c3 = result.Report!["coverage"]!["c3"]!.AsArray()
            .Select(item => item!.GetValue<string>())
            .ToArray();
        Assert.Equal(4, c3.Length);
        Assert.Contains(c3, item => item.StartsWith("sl=", StringComparison.Ordinal));
        Assert.Contains(c3, item => item.StartsWith("cf=", StringComparison.Ordinal));
        Assert.Contains(c3, item => item.StartsWith("ttsFirstPacket=", StringComparison.Ordinal));
        Assert.Contains(c3, item => item.StartsWith("playStart=", StringComparison.Ordinal));

        var human = JsonlRunner.Run(
            RepoPaths.TestData(ContractFixtures.CoverageDefect), json: false);
        Assert.Contains("[C-3][FAIL]", human.Stdout);
        Assert.Contains("数据完整性缺陷", human.Stdout);
    }

    [Fact]
    [Trait("contract", "C-2")]
    public void C2_不播报会话缺播放样本不算缺陷()
    {
        var result = JsonlRunner.Run(RepoPaths.TestData(ContractFixtures.NonPlayback));
        result.AssertPass("C-2：不播报模式按 D-18 不产 SL/CF/TTS/Play 样本，不得据此判 FAIL");

        var c2 = result.Report!["coverage"]!["c2"]!.AsArray()
            .Select(item => item!.GetValue<string>())
            .ToArray();
        Assert.Equal(4, c2.Length);
        Assert.Empty(result.Report!["coverage"]!["c1"]!.AsArray());
        Assert.Empty(result.Report!["coverage"]!["c3"]!.AsArray());
    }

    [Fact]
    [Trait("contract", "E-6")]
    public void E6_n等于0_却把测量值写成_0_时判违规()
    {
        using var workspace = new TempWorkspace();
        var mutated = ContractFixtures.ReplaceFirst(
            ContractFixtures.Read(ContractFixtures.NonPlayback), "\"p50ms\":null", "\"p50ms\":0");
        var path = workspace.Write(ContractFixtures.NonPlayback, mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-STATS", "E-6：n=0 的 p50/p95/min/max 必须 null，写 0 会制造「0ms 延迟」的假象");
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
