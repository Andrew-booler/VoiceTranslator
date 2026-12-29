using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// F702-6 样本量三档（契约 §2.4 + §10 E-3/E-10）：
/// n=1 → insufficient / sl 判 insufficient-samples；n=35 → descriptive / sl pass；
/// n=120 → acceptance / sl pass；CF 无门槛，任何 n 都是 not-adjudicated。
/// </summary>
public sealed class Fr702SampleTierTests
{
    [Theory]
    [Trait("contract", "F702-6")]
    [InlineData(1, "insufficient", "insufficient-samples")]
    [InlineData(35, "descriptive", "pass")]
    [InlineData(120, "acceptance", "pass")]
    public void F702_6_样本量三档与三态判定(int segments, string expectedSufficiency, string expectedVerdict)
    {
        using var workspace = new TempWorkspace();
        var jsonl = LatencyJsonlFactory.BuildPlaybackSession(segments);
        var path = workspace.Write("session-20261229-120000.latency.jsonl", jsonl);

        var result = JsonlRunner.Run(path);
        result.AssertPass($"F702-6 n={segments} 的替身会话应通过结构校验");
        Assert.Equal(segments, result.Report!["recomputed"]!["metrics"]!["sl"]!["n"]!.GetValue<int>());

        var summary = ContractFixtures.Records(jsonl)[^1];
        Assert.Equal(8, summary["metrics"]!.AsObject().Count);
        Assert.Equal(7, summary["sampleCoverage"]!.AsObject().Count);

        Assert.Equal(expectedSufficiency, summary["sufficiency"]!["sl"]!.GetValue<string>());
        Assert.Equal(expectedVerdict, summary["verdict"]!["sl"]!.GetValue<string>());
        // E-3：CF 本期无门槛 → 任何样本量都是 not-adjudicated（包括 n=120）。
        Assert.Equal("not-adjudicated", summary["verdict"]!["cf"]!.GetValue<string>());
        // TTFTA 是会话级：单会话 n=1，未达 100 → insufficient-samples。
        Assert.Equal("insufficient-samples", summary["verdict"]!["ttfta"]!.GetValue<string>());
        foreach (var key in new[] { "tl", "mt", "ttsFirstPacket", "playStart", "asrFinalize" })
        {
            Assert.Equal("not-adjudicated", summary["verdict"]![key]!.GetValue<string>());
        }

        Assert.DoesNotContain(
            ((IEnumerable<KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>>)summary["sufficiency"]!)
                .Select(pair => pair.Value!.GetValue<string>()),
            state => state is not ("acceptance" or "descriptive" or "insufficient"));
        Assert.DoesNotContain(
            ((IEnumerable<KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>>)summary["verdict"]!)
                .Select(pair => pair.Value!.GetValue<string>()),
            state => state is not ("pass" or "fail" or "insufficient-samples" or "not-adjudicated"));
    }

    [Fact]
    [Trait("contract", "F702-6")]
    public void F702_6_自造第四种三态时判违规()
    {
        using var workspace = new TempWorkspace();
        var jsonl = LatencyJsonlFactory.BuildPlaybackSession(35);
        var mutated = ContractFixtures.ReplaceFirst(jsonl, "\"sl\":\"descriptive\"", "\"sl\":\"almost\"");
        var path = workspace.Write("session-20261229-120000.latency.jsonl", mutated);

        JsonlRunner.Run(path).AssertViolation("E-SUFFICIENCY", "三态只有 acceptance/descriptive/insufficient");
    }

    [Fact]
    [Trait("contract", "E-3")]
    public void E3_n_达到_acceptance_时无门槛指标仍不得写_insufficient_samples()
    {
        using var workspace = new TempWorkspace();
        var jsonl = LatencyJsonlFactory.BuildPlaybackSession(120);
        var mutated = ContractFixtures.ReplaceFirst(
            jsonl, "\"cf\":\"not-adjudicated\"", "\"cf\":\"insufficient-samples\"");
        var path = workspace.Write("session-20261229-120000.latency.jsonl", mutated);

        JsonlRunner.Run(path).AssertViolation(
            "E-VERDICT", "E-3 真值表：无门槛 → not-adjudicated，与 n 无关");
    }
}
