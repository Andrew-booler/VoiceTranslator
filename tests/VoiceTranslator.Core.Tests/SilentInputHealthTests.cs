using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// FR-105 的两种「没有有效输入」文案：完全没有采集回调（设备被占用/选错）与
/// 有回调但连续静音（系统静音/音源没出声），后者是 M4 新增的判定。
/// </summary>
public sealed class SilentInputHealthTests
{
    [Fact]
    public void Silent_Input_Is_Reported_With_Seconds()
    {
        var alert = SessionHealthText.Alert(new SessionHealth { SilentInputFor = TimeSpan.FromSeconds(7) });

        Assert.NotNull(alert);
        Assert.Contains("已经 7 秒没听到有效声音", alert);
        Assert.Contains("系统可能静音", alert);
    }

    [Fact]
    public void No_Callback_Wins_Over_Silent_Input()
    {
        var alert = SessionHealthText.Alert(new SessionHealth
        {
            NoAudioInput = true,
            SilentInputFor = TimeSpan.FromSeconds(9),
        });

        Assert.NotNull(alert);
        Assert.Contains("没有收到任何声音", alert);
        Assert.DoesNotContain("已经 9 秒没听到有效声音", alert);
    }

    [Fact]
    public void Healthy_Session_Has_No_Alert()
    {
        Assert.Null(SessionHealthText.Alert(new SessionHealth { SilentInputFor = null }));
    }
}
