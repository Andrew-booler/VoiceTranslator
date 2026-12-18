namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 界面新输入的供应商密钥（设置窗口）。只用于写入用户配置文件并更新内存配置，
/// <see cref="ToString"/> 故意不包含密钥值，避免被顺手拼进日志或告警（NFR-08）。
/// 属性为 <c>null</c> 表示「用户没改这一家」，空串按未输入处理。
/// </summary>
public sealed record ProviderApiKeys(string? Asr, string? Mt, string? Tts)
{
    public static ProviderApiKeys None { get; } = new(null, null, null);

    /// <summary>把输入框的内容折成待写值：去首尾空白，空白视为未输入。</summary>
    public static ProviderApiKeys FromInputs(string? asr, string? mt, string? tts) =>
        new(Normalize(asr), Normalize(mt), Normalize(tts));

    public bool HasAny => Asr is not null || Mt is not null || Tts is not null;

    public override string ToString() =>
        $"ProviderApiKeys(asr:{(Asr is null ? "未改" : "已填")}, mt:{(Mt is null ? "未改" : "已填")}, tts:{(Tts is null ? "未改" : "已填")})";

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
