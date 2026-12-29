using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-702 W2 的「功能是否已落地」探针：类型名由契约 §4.8/W2 冻结。
/// 失败信息明确标注「功能未实现」，避免把红灯误读成测试缺陷。
/// </summary>
public sealed class Fr702ImplementationPresenceTests
{
    [Fact]
    [Trait("contract", "W2")]
    public void W2_Core_提供_SegmentTiming_与_SessionLatencyExport()
    {
        var assembly = typeof(VoiceTranslator.Core.Diagnostics.RuntimeLog).Assembly;
        var missing = new[] { "VoiceTranslator.Core.Presentation.SegmentTiming", "VoiceTranslator.Core.Presentation.SessionLatencyExport" }
            .Where(name => assembly.GetType(name) is null)
            .ToArray();

        if (missing.Length > 0)
        {
            Assert.Fail(
                "功能未实现（W2）：Core 缺少 " + string.Join(", ", missing)
                + "。契约 §4.8 与 WBS W2 冻结了这两个类型的落点；这是实现缺失，不是用例缺陷。");
        }
    }
}
