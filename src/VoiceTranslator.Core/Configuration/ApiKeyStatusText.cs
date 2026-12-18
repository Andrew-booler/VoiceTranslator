namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 密钥状态的展示文案（设置窗口）：只说明「配没配」「从哪来」，已配置时最多露出末尾几位，
/// **绝不输出完整密钥**（NFR-08）。密钥很短时连末尾几位也不露，只看长度就能猜出大半。
/// </summary>
public static class ApiKeyStatusText
{
    /// <summary>短于该长度时不露末尾几位，只显示「已配置」。</summary>
    public const int MinLengthForTail = 12;

    /// <summary>末尾露出的位数。</summary>
    public const int TailLength = 4;

    /// <summary>例：已配置（末 4 位 ····wxyz）· 来源：用户配置 / 未配置（也可用环境变量 VT_ASR_API_KEY）。</summary>
    public static string Describe(string? apiKey, ApiKeySource source, string environmentVariable)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return $"未配置（也可用环境变量 {environmentVariable}）";
        }

        var tail = apiKey.Length >= MinLengthForTail
            ? $"（末 {TailLength} 位 ····{apiKey[^TailLength..]}）"
            : "（密钥较短，不回显）";
        return $"已配置{tail}· 来源：{source.ToDisplayName()}";
    }
}
