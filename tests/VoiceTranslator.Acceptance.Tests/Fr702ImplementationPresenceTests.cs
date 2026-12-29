using System.Reflection;
using VoiceTranslator.Acceptance.Tests.Infrastructure;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// W2 实现范围探针：类型/属性名由契约 §4.8、§10.10 E-8/E-9 冻结。
/// 失败信息标注「功能未实现」，避免把红灯误读成测试缺陷；不推导实现细节。
/// </summary>
public sealed class Fr702ImplementationPresenceTests
{
    [Fact]
    [Trait("contract", "W2")]
    public void W2_Core_提供_SegmentTiming_与_SessionLatencyExport()
    {
        var assembly = typeof(VoiceTranslator.Core.Diagnostics.RuntimeLog).Assembly;
        var missing = new[]
            {
                "VoiceTranslator.Core.Presentation.SegmentTiming",
                "VoiceTranslator.Core.Presentation.SessionLatencyExport",
            }
            .Where(name => assembly.GetType(name) is null)
            .ToArray();

        if (missing.Length > 0)
        {
            Assert.Fail(
                "功能未实现（W2）：Core 缺少 " + string.Join(", ", missing)
                + "。契约 §4.8 与 WBS W2 冻结了这两个类型的落点；这是实现缺失，不是用例缺陷。");
        }
    }

    [Fact]
    [Trait("contract", "E-8")]
    public void E8_Segment_提供_SegmentAudioOrigin_与只读_AudioOrigin()
    {
        var assembly = typeof(Segment).Assembly;
        var originType = assembly.GetType("VoiceTranslator.Core.Pipeline.SegmentAudioOrigin");
        if (originType is null || !originType.IsEnum)
        {
            Assert.Fail(
                "功能未实现（E-8/W2）：Core.Pipeline 缺少枚举 SegmentAudioOrigin（5 值来源字段）。"
                + "契约 §10.10 E-8 已冻结；这是实现缺失，不是用例缺陷。");
            return;
        }

        Assert.Equal(
            new HashSet<string> { "LocalVad", "ServerSentenceEnd", "ForcedTruncation", "StopFlush", "SplitShare" },
            Enum.GetNames(originType).ToHashSet());

        var property = typeof(Segment).GetProperty("AudioOrigin");
        if (property is null || property.PropertyType != originType || property.CanWrite)
        {
            Assert.Fail(
                "功能未实现（E-8/W2）：Segment.AudioOrigin 必须是只读属性且类型为 SegmentAudioOrigin。"
                + "契约 §10.10 E-8 已冻结；这是实现缺失，不是用例缺陷。");
        }
    }

    [Fact]
    [Trait("contract", "E-9")]
    public void E9_Segment_提供只读_EchoStrategy()
    {
        var property = typeof(Segment).GetProperty("EchoStrategy");
        if (property is null)
        {
            Assert.Fail(
                "功能未实现（E-9/W2）：Segment.EchoStrategy 不存在；契约 §10.10 E-9 要求"
                + "仅 EchoSuppressed 丢弃时非空。这是实现缺失，不是用例缺陷。");
            return;
        }

        Assert.Equal(typeof(EchoSuppressionStrategy?), property.PropertyType);
        Assert.False(property.CanWrite, "E-9：Segment.EchoStrategy 必须是只读字段");
    }
}
