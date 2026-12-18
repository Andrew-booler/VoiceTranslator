using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 配置取证文本（NFR-08）：只写「是否配置 / 来自哪一层」与公开参数，
/// 密钥值、首尾片段都不进入日志。启动时逐行写进日志，用于还原一次会话的配置来源。
/// </summary>
public static class ConfigurationLogText
{
    /// <summary>配置加载来源与告警（不含密钥值）。</summary>
    public static IReadOnlyList<string> DescribeLoad(ConfigurationLoadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new[]
        {
            $"基础配置 {result.BaseConfigurationPath}：{(result.BaseFileLoaded ? "已加载" : "未找到或不可读（按内置默认）")}",
            $"用户配置 {result.UserConfigurationPath}：{(result.UserFileLoaded ? "已加载" : "未找到（只用基础配置/环境变量/内置默认）")}",
            $"配置告警 {result.Warnings.Count} 条"
            + (result.Warnings.Count == 0 ? "。" : "：" + string.Join("；", result.Warnings.Select(warning => $"[{warning.Id}] {warning.DisplayText}"))),
        };
    }

    /// <summary>生效配置快照（逐行），调用方按 Configuration 归类写入日志。</summary>
    public static IReadOnlyList<string> Describe(AppConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var providers = configuration.Providers;
        var audio = configuration.Audio;
        var ui = configuration.Ui;

        return new[]
        {
            $"providers.asr：type={providers.Asr.Type}；endpoint={DescribeText(providers.Asr.Endpoint)}；"
            + $"appId={DescribeText(providers.Asr.AppId)}；apiKey={DescribeKey(providers.Asr.ApiKeySource)}",
            $"providers.mt：type={providers.Mt.Type}；contextSegments={providers.Mt.ContextSegments}；"
            + $"apiKey={DescribeKey(providers.Mt.ApiKeySource)}",
            $"providers.tts：type={providers.Tts.Type}；voice={DescribeText(providers.Tts.Voice)}；"
            + $"speed={providers.Tts.Speed}；concurrency={providers.Tts.Concurrency}；apiKey={DescribeKey(providers.Tts.ApiKeySource)}",
            $"audio.input：source={audio.Input.Source}；device={DescribeText(audio.Input.Device)}；app={DescribeText(audio.Input.App)}",
            $"audio.capture：bufferSeconds={audio.Capture.BufferSeconds}",
            $"audio.vad：speechThresholdDbfs={audio.Vad.SpeechThresholdDbfs}；endSilenceMs={audio.Vad.EndSilenceMs}；"
            + $"firstSegmentEndSilenceMs={audio.Vad.FirstSegmentEndSilenceMs}；maxSegmentMs={audio.Vad.MaxSegmentMs}；"
            + $"minSpeechMs={audio.Vad.MinSpeechMs}；preRollMs={audio.Vad.PreRollMs}；"
            + $"silenceGateDbfs={audio.Vad.SilenceGateDbfs}；silenceGateHoldMs={audio.Vad.SilenceGateHoldMs}",
            $"audio.output：device={DescribeText(audio.Output.Device)}；volume={audio.Output.Volume}；mute={audio.Output.Mute}；"
            + $"speak={audio.Output.Speak}；backlogMaxAudioMs={audio.Output.BacklogMaxAudioMs}；"
            + $"backlogMaxSegments={audio.Output.BacklogMaxSegments}；ducking={audio.Output.Ducking}；"
            + $"channelBias={audio.Output.ChannelBias}",
            $"audio.echo：enabled={audio.Echo.Enabled}；windowLeadGuardMs={audio.Echo.WindowLeadGuardMs}；"
            + $"windowTailGuardMs={audio.Echo.WindowTailGuardMs}；textSimilarityThreshold={audio.Echo.TextSimilarityThreshold}；"
            + $"textLookbackMs={audio.Echo.TextLookbackMs}",
            $"ui：subtitles={ui.Subtitles.ToConfigurationValue()}；sourceLanguage={ui.SourceLanguage.ToConfigurationValue()}；"
            + $"sessionLog={ui.SessionLog}",
            $"diagnostics：debug={configuration.Diagnostics.Debug}",
        };
    }

    private static string DescribeKey(ApiKeySource source) =>
        source == ApiKeySource.NotConfigured ? "未配置" : $"已配置（来源：{source.ToDisplayName()}）";

    private static string DescribeText(string value) => string.IsNullOrWhiteSpace(value) ? "（空）" : value;
}
