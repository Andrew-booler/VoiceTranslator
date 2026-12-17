namespace VoiceTranslator.Core.Audio;

/// <summary>播报声道的偏置方向（FR-403 扩展）：把本应用播出的译文单声道化后只放到一侧。</summary>
public enum OutputChannelBias
{
    /// <summary>不偏置，左右声道都放译文（默认）。</summary>
    None,

    /// <summary>只放左声道。</summary>
    Left,

    /// <summary>只放右声道。</summary>
    Right,
}

/// <summary>
/// 声道偏置的纯规则（便于单测）：只作用于本应用播出的译文，**不改变**系统原声与其它应用的声道分布；
/// 完整分离需要虚拟声卡/APO 接管系统输出，不在本实现范围内。
/// </summary>
public static class ChannelBiasRules
{
    public const string Off = "off";
    public const string Left = "left";
    public const string Right = "right";

    /// <summary>解析配置值；未知值回退 <see cref="OutputChannelBias.None"/>。</summary>
    public static OutputChannelBias Parse(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Left => OutputChannelBias.Left,
        Right => OutputChannelBias.Right,
        _ => OutputChannelBias.None,
    };

    /// <summary>配置值是否合法（off / left / right）。</summary>
    public static bool IsKnown(string? value) =>
        Parse(value) != OutputChannelBias.None || string.Equals((value ?? string.Empty).Trim(), Off, StringComparison.OrdinalIgnoreCase);

    /// <summary>设备不足双声道时无法偏置，降级为正常双声道/单声道输出。</summary>
    public static bool IsDegraded(OutputChannelBias bias, int deviceChannels) =>
        bias != OutputChannelBias.None && deviceChannels < 2;

    /// <summary>偏置目标声道索引；不偏置或降级时返回 -1（表示所有声道都写）。</summary>
    public static int TargetChannel(OutputChannelBias bias, int deviceChannels)
    {
        if (IsDegraded(bias, deviceChannels))
        {
            return -1;
        }

        return bias switch
        {
            OutputChannelBias.Left => 0,
            OutputChannelBias.Right => 1,
            _ => -1,
        };
    }

    /// <summary>该声道是否应当写静音（偏置生效时，非目标声道静音）。</summary>
    public static bool IsSilenced(OutputChannelBias bias, int deviceChannels, int channel)
    {
        var target = TargetChannel(bias, deviceChannels);
        return target >= 0 && channel != target;
    }
}
