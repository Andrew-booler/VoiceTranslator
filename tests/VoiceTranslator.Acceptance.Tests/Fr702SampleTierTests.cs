using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// F702-6 样本量三档（契约 §2.4）：n=1 → insufficient、n=35 → descriptive、n=120 → acceptance；
/// 三态之外不允许出现第四种状态，n 不足时 verdict 必须是 insufficient-samples。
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
        var name = "session-20261229-120000.latency.jsonl";
        var path = workspace.Write(name, jsonl);

        var result = JsonlRunner.Run(path);
        result.AssertPass($"F702-6 n={segments} 的替身会话应通过结构校验");
        Assert.Equal(segments, result.Report!["recomputed"]!["metrics"]!["sl"]!["n"]!.GetValue<int>());

        var records = ContractFixtures.Records(jsonl);
        var sufficiency = records[^1]["sufficiency"]!;
        var verdict = records[^1]["verdict"]!;
        Assert.Equal(expectedSufficiency, sufficiency["sl"]!.GetValue<string>());
        Assert.Equal(expectedVerdict, verdict["sl"]!.GetValue<string>());

        var sufficiencyStates = ((IEnumerable<KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>>)sufficiency)
            .Select(pair => pair.Value!.GetValue<string>())
            .ToArray();
        var verdictStates = ((IEnumerable<KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>>)verdict)
            .Select(pair => pair.Value!.GetValue<string>())
            .ToArray();
        Assert.DoesNotContain(
            sufficiencyStates,
            state => state is not ("acceptance" or "descriptive" or "insufficient"));
        Assert.DoesNotContain(
            verdictStates,
            state => state is not ("pass" or "fail" or "insufficient-samples" or "not-adjudicated"));
    }

    [Fact]
    [Trait("contract", "F702-6")]
    public void F702_6_自造第四种状态时判违规()
    {
        using var workspace = new TempWorkspace();
        var jsonl = LatencyJsonlFactory.BuildPlaybackSession(35);
        var mutated = ContractFixtures.ReplaceFirst(jsonl, "\"sl\":\"descriptive\"", "\"sl\":\"almost\"");
        var path = workspace.Write("session-20261229-120000.latency.jsonl", mutated);

        JsonlRunner.Run(path).AssertViolation("E-SUFFICIENCY", "三态只有 acceptance/descriptive/insufficient");
    }
}
