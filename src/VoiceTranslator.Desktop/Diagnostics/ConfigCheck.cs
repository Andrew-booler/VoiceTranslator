using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 打印配置加载结果：只有来源与是否配置，绝不回显密钥值（NFR-08）。
/// </summary>
internal static class ConfigCheck
{
    public static int Run(ConfigurationLoadResult result)
    {
        var configuration = result.Configuration;

        Console.WriteLine("[config] 开始检查配置解析结果…");
        Console.WriteLine($"[config] 基础配置：{result.BaseConfigurationPath}（{(result.BaseFileLoaded ? "已加载" : "未找到，按内置默认处理")}）");
        Console.WriteLine($"[config] 用户配置：{result.UserConfigurationPath}（{(result.UserFileLoaded ? "已加载" : "未找到，回退环境变量与默认值")}）");
        Console.WriteLine("[config] 覆盖顺序：用户配置 > 环境变量 > 仓库 appsettings.json > 内置默认");

        PrintProvider("providers.asr", configuration.Providers.Asr.Type, configuration.Providers.Asr.ApiKeySource,
            $"appId={(string.IsNullOrWhiteSpace(configuration.Providers.Asr.AppId) ? "未配置" : "已配置")}, "
            + $"endpoint={(string.IsNullOrWhiteSpace(configuration.Providers.Asr.Endpoint) ? "适配器内置默认" : configuration.Providers.Asr.Endpoint)}, "
            + $"maxSentenceSilence={configuration.Providers.Asr.MaxSentenceSilence}ms, "
            + $"maxUtteranceSeconds={configuration.Providers.Asr.MaxUtteranceSeconds}s");
        PrintProvider("providers.mt ", configuration.Providers.Mt.Type, configuration.Providers.Mt.ApiKeySource,
            $"contextSegments={configuration.Providers.Mt.ContextSegments}");
        PrintProvider("providers.tts", configuration.Providers.Tts.Type, configuration.Providers.Tts.ApiKeySource,
            $"voice={(string.IsNullOrWhiteSpace(configuration.Providers.Tts.Voice) ? "供应商默认" : configuration.Providers.Tts.Voice)}, "
            + $"speed={configuration.Providers.Tts.Speed}, concurrency={configuration.Providers.Tts.Concurrency}");

        var audio = configuration.Audio;
        Console.WriteLine($"[config] audio.input：source={audio.Input.Source}, "
                          + $"device={(string.IsNullOrWhiteSpace(audio.Input.Device) ? "系统默认" : audio.Input.Device)}");
        Console.WriteLine($"[config] audio.capture.bufferSeconds={audio.Capture.BufferSeconds}");
        Console.WriteLine($"[config] audio.vad：speechThresholdDbfs={audio.Vad.SpeechThresholdDbfs}, endSilenceMs={audio.Vad.EndSilenceMs}, "
                          + $"firstSegmentEndSilenceMs={audio.Vad.FirstSegmentEndSilenceMs}, maxSegmentMs={audio.Vad.MaxSegmentMs}, "
                          + $"minSpeechMs={audio.Vad.MinSpeechMs}, preRollMs={audio.Vad.PreRollMs}, "
                          + $"silenceGateDbfs={audio.Vad.SilenceGateDbfs}, silenceGateHoldMs={audio.Vad.SilenceGateHoldMs}");
        Console.WriteLine($"[config] audio.output：device={(string.IsNullOrWhiteSpace(audio.Output.Device) ? "系统默认" : audio.Output.Device)}, "
                          + $"volume={audio.Output.Volume}, mute={audio.Output.Mute}, "
                          + $"backlogMaxAudioMs={audio.Output.BacklogMaxAudioMs}, backlogMaxSegments={audio.Output.BacklogMaxSegments}");
        Console.WriteLine($"[config] audio.echo：enabled={audio.Echo.Enabled}, windowLeadGuardMs={audio.Echo.WindowLeadGuardMs}, "
                          + $"windowTailGuardMs={audio.Echo.WindowTailGuardMs}, textSimilarityThreshold={audio.Echo.TextSimilarityThreshold}, "
                          + $"textLookbackMs={audio.Echo.TextLookbackMs}");

        if (result.Warnings.Count == 0)
        {
            Console.WriteLine("[config] 警告：无");
        }
        else
        {
            Console.WriteLine($"[config] 警告（{result.Warnings.Count} 条）：");
            foreach (var warning in result.Warnings)
            {
                Console.WriteLine($"[config]   - [{warning.Id}] {warning.DisplayText}");
            }
        }

        Console.WriteLine($"[config] 结果：{(result.AllApiKeysConfigured ? "PASS（三家密钥均已配置）" : "FAIL（存在未配置的密钥）")}");
        Console.WriteLine("           未配置密钥不影响 M0 的端点可达性验证，但无法做鉴权调用。");
        return result.AllApiKeysConfigured ? 0 : 1;
    }

    private static void PrintProvider(string key, string type, ApiKeySource source, string detail)
    {
        var keyState = source == ApiKeySource.NotConfigured ? "未配置" : $"已配置（来源：{source.ToDisplayName()}）";
        Console.WriteLine($"[config] {key} type={type}, apiKey={keyState}, {detail}");
    }
}
