using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// 播报声道偏置的纯规则（FR-403 扩展）：配置解析、单声道降级、目标声道与非目标声道静音。
/// 实际写入设备格式的样本由 Desktop 的 PcmConverter 完成，靠 `--verify-pan` 实测。
/// </summary>
public sealed class ChannelBiasRulesTests
{
    [Theory]
    [InlineData("off", OutputChannelBias.None)]
    [InlineData("left", OutputChannelBias.Left)]
    [InlineData("RIGHT", OutputChannelBias.Right)]
    [InlineData("", OutputChannelBias.None)]
    [InlineData("center", OutputChannelBias.None)]
    [InlineData(null, OutputChannelBias.None)]
    public void Parse_Maps_Known_Values_And_Falls_Back_To_None(string? value, OutputChannelBias expected)
    {
        Assert.Equal(expected, ChannelBiasRules.Parse(value));
    }

    [Fact]
    public void IsKnown_Accepts_Only_Off_Left_Right()
    {
        Assert.True(ChannelBiasRules.IsKnown("off"));
        Assert.True(ChannelBiasRules.IsKnown(" Left "));
        Assert.True(ChannelBiasRules.IsKnown("right"));
        Assert.False(ChannelBiasRules.IsKnown("center"));
        Assert.False(ChannelBiasRules.IsKnown(string.Empty));
    }

    [Theory]
    [InlineData(OutputChannelBias.None, 1, false)]
    [InlineData(OutputChannelBias.None, 2, false)]
    [InlineData(OutputChannelBias.Left, 1, true)]
    [InlineData(OutputChannelBias.Right, 1, true)]
    [InlineData(OutputChannelBias.Left, 2, false)]
    [InlineData(OutputChannelBias.Right, 6, false)]
    public void IsDegraded_When_Device_Has_Less_Than_Two_Channels(OutputChannelBias bias, int channels, bool expected)
    {
        Assert.Equal(expected, ChannelBiasRules.IsDegraded(bias, channels));
    }

    [Theory]
    [InlineData(OutputChannelBias.None, 2, -1)]
    [InlineData(OutputChannelBias.Left, 2, 0)]
    [InlineData(OutputChannelBias.Right, 2, 1)]
    [InlineData(OutputChannelBias.Right, 6, 1)]
    [InlineData(OutputChannelBias.Left, 1, -1)]
    public void TargetChannel_Follows_Bias_And_Degrades(OutputChannelBias bias, int channels, int expected)
    {
        Assert.Equal(expected, ChannelBiasRules.TargetChannel(bias, channels));
    }

    [Theory]
    [InlineData(OutputChannelBias.Right, 2, 0, true)]
    [InlineData(OutputChannelBias.Right, 2, 1, false)]
    [InlineData(OutputChannelBias.Left, 2, 0, false)]
    [InlineData(OutputChannelBias.Left, 2, 1, true)]
    [InlineData(OutputChannelBias.None, 2, 0, false)]
    [InlineData(OutputChannelBias.Left, 1, 0, false)]
    public void IsSilenced_Only_Non_Target_Channel_When_Bias_Applies(OutputChannelBias bias, int channels, int channel, bool expected)
    {
        Assert.Equal(expected, ChannelBiasRules.IsSilenced(bias, channels, channel));
    }

    [Fact]
    public void Multi_Channel_Device_Keeps_Other_Channels_Silent()
    {
        // 5.1：只写 FL/FR 中的一侧，其余声道（中置、环绕、LFE）保持静音，避免重复播报。
        for (var channel = 2; channel < 6; channel++)
        {
            Assert.True(ChannelBiasRules.IsSilenced(OutputChannelBias.Left, 6, channel));
        }
    }
}
