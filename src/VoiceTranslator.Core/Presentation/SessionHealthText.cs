namespace VoiceTranslator.Core.Presentation;

/// <summary>某阶段处于熔断暂停期的剩余时长（FR-507）。</summary>
public sealed record StagePause(string Stage, TimeSpan Remaining);

/// <summary>
/// 会话健康度的界面无关投影：失败、阶段暂停、无有效音频三类需要提示用户的状态。
/// 文案由 <see cref="SessionHealthText"/> 统一生成，便于单测与后续本地化。
/// </summary>
public sealed record SessionHealth
{
    /// <summary>会话线程异常摘要（类型 + 消息，不含密钥）。</summary>
    public string? FailureMessage { get; init; }

    public IReadOnlyList<StagePause> Pauses { get; init; } = Array.Empty<StagePause>();

    /// <summary>会话运行中但长时间没有采集回调或设备字节（FR-105）。</summary>
    public bool NoAudioInput { get; init; }

    /// <summary>
    /// 有采集回调但连续多久没有有效信号（FR-105）：系统静音、音源没有出声或音量过低时设置；
    /// 为 null 表示信号正常或仍在阈值内。
    /// </summary>
    public TimeSpan? SilentInputFor { get; init; }
}

/// <summary>把 <see cref="SessionHealth"/> 折成可读的告警文案；无需提示时返回 null。</summary>
public static class SessionHealthText
{
    public static string? Alert(SessionHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);

        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(health.FailureMessage))
        {
            parts.Add($"会话异常：{health.FailureMessage}（会话已停止，请检查设备或供应商后重新开始）");
        }

        foreach (var pause in health.Pauses)
        {
            parts.Add(
                $"{pause.Stage}阶段暂停（FR-507）：连续失败触发熔断，剩余 {Math.Max(0, pause.Remaining.TotalSeconds):F0}s，"
                + "期间新段直接跳过，恢复后只处理新段；请检查网络、密钥或额度。");
        }

        if (health.NoAudioInput)
        {
            parts.Add("未检测到有效音频输入（FR-105）：请检查设备是否被占用、系统是否静音，或音源是否选对。");
        }
        else if (health.SilentInputFor is { } silent && silent.TotalSeconds >= 1)
        {
            parts.Add($"有采集回调但已连续 {silent.TotalSeconds:F0}s 没有声音（FR-105）：系统可能静音、音量过低，或音源当前没有出声。");
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }
}
