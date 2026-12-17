using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

public sealed class SessionHealthTextTests
{
    [Fact]
    public void Healthy_Session_Produces_No_Alert()
    {
        Assert.Null(SessionHealthText.Alert(new SessionHealth()));
    }

    [Fact]
    public void Failure_Is_Rendered_As_Readable_Alert()
    {
        var alert = SessionHealthText.Alert(new SessionHealth
        {
            FailureMessage = "InvalidOperationException: 设备已断开",
        });

        Assert.NotNull(alert);
        Assert.Contains("设备已断开", alert, StringComparison.Ordinal);
        Assert.Contains("会话异常", alert, StringComparison.Ordinal);
    }

    [Fact]
    public void Paused_Stage_Reports_Remaining_Time()
    {
        var alert = SessionHealthText.Alert(new SessionHealth
        {
            Pauses = new[] { new StagePause("翻译", TimeSpan.FromSeconds(12.4)) },
        });

        Assert.NotNull(alert);
        Assert.Contains("翻译连续失败", alert, StringComparison.Ordinal);
        Assert.Contains("12s", alert, StringComparison.Ordinal);
        Assert.Contains("自动恢复", alert, StringComparison.Ordinal);
    }

    [Fact]
    public void No_Audio_Input_Is_Explained_Without_Internal_Codes()
    {
        var alert = SessionHealthText.Alert(new SessionHealth { NoAudioInput = true });

        Assert.NotNull(alert);
        Assert.Contains("没有收到任何声音", alert, StringComparison.Ordinal);
        Assert.Contains("设备", alert, StringComparison.Ordinal);
        Assert.DoesNotContain("FR-", alert, StringComparison.Ordinal);
    }
}
