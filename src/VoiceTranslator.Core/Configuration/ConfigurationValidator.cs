namespace VoiceTranslator.Core.Configuration;

/// <summary>告警类别：配置类随配置文件生效；运行类只在会话运行期存在。</summary>
public enum ConfigurationWarningKind
{
    /// <summary>配置类：来自配置文件/设置，改动后由「下次会话」或「重启」生效。</summary>
    Configuration,

    /// <summary>运行类：会话运行中才出现的告警，不写配置。</summary>
    Runtime,
}

/// <summary>
/// 一条配置告警：<see cref="Id"/> 是稳定编号（即配置键，用于在日志里配对「出现 / 解除」），
/// <see cref="Message"/> 是给用户看的原因。<see cref="RequiresRestart"/> 为真的告警只能靠重启消除
/// （例如基础配置文件缺失/损坏），界面文案会明确标注「重启后生效」。
/// </summary>
public sealed record ConfigurationWarning(
    string Id,
    string Message,
    ConfigurationWarningKind Kind = ConfigurationWarningKind.Configuration,
    bool RequiresRestart = false)
{
    /// <summary>界面/日志展示用文案：需要重启才生效的告警会带上标注。</summary>
    public string DisplayText => RequiresRestart ? $"{Message}（重启后生效）" : Message;

    public override string ToString() => DisplayText;
}

/// <summary>校验结果：可生效的配置（越界/非法值已回退默认）与告警清单。</summary>
public sealed record ConfigurationValidationResult(
    AppConfiguration Configuration,
    IReadOnlyList<ConfigurationWarning> Warnings);

/// <summary>
/// 配置校验的纯函数（给定一份配置 → 告警清单 + 回退后的可生效配置）。
/// 可在任意时刻对「当前生效配置」或「用户刚保存的新配置」求值：
/// 程序启动、设置保存之后、会话启动之前都用它，界面告警与日志始终对应当前配置。
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>只求告警，不关心回退后的配置。</summary>
    public static IReadOnlyList<ConfigurationWarning> Validate(AppConfiguration configuration) =>
        Sanitize(configuration).Warnings;

    /// <summary>校验并回退越界/非法值（不修改传入对象），返回可生效配置与告警。</summary>
    public static ConfigurationValidationResult Sanitize(AppConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var warnings = new List<ConfigurationWarning>();
        var providers = configuration.Providers;
        var audio = configuration.Audio;

        var asr = providers.Asr with
        {
            MaxSentenceSilence = InRange(
                warnings,
                "providers.asr.maxSentenceSilence",
                providers.Asr.MaxSentenceSilence,
                200,
                6000,
                AsrConfiguration.DefaultMaxSentenceSilence),
            MaxUtteranceSeconds = InRange(
                warnings,
                "providers.asr.maxUtteranceSeconds",
                providers.Asr.MaxUtteranceSeconds,
                3,
                30,
                AsrConfiguration.DefaultMaxUtteranceSeconds),
        };

        if (string.Equals(asr.Type, "tencent", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(asr.AppId))
        {
            warnings.Add(Warning(
                "providers.asr.appId",
                "providers.asr.appId 未配置：选用腾讯云 ASR（tencent）时必须提供应用 ID（阿里百炼不需要）。"));
        }

        AddMissingKeyWarning(warnings, "providers.asr.apiKey", ConfigurationLoader.AsrApiKeyVariable, asr.ApiKeySource);
        AddMissingKeyWarning(warnings, "providers.mt.apiKey", ConfigurationLoader.MtApiKeyVariable, providers.Mt.ApiKeySource);
        // 不播报时不需要合成密钥，不必告警（播报关闭是默认设置）。
        if (audio.Output.Speak)
        {
            AddMissingKeyWarning(warnings, "providers.tts.apiKey", ConfigurationLoader.TtsApiKeyVariable, providers.Tts.ApiKeySource);
        }

        var speed = providers.Tts.Speed;
        if (double.IsNaN(speed) || speed <= 0)
        {
            warnings.Add(Warning(
                "providers.tts.speed",
                $"providers.tts.speed 取值为 {speed}，不是有效语速，已回退默认 {TtsConfiguration.DefaultSpeed}。"));
            speed = TtsConfiguration.DefaultSpeed;
        }

        var contextSegments = providers.Mt.ContextSegments;
        if (contextSegments < 0)
        {
            warnings.Add(Warning(
                "providers.mt.contextSegments",
                $"providers.mt.contextSegments 取值为 {contextSegments}，不能为负，已回退默认 {MtConfiguration.DefaultContextSegments}。"));
            contextSegments = MtConfiguration.DefaultContextSegments;
        }

        var tts = providers.Tts with
        {
            Speed = speed,
            Concurrency = InRange(
                warnings,
                "providers.tts.concurrency",
                providers.Tts.Concurrency,
                1,
                2,
                TtsConfiguration.DefaultConcurrency),
        };

        var inputSource = ResolveInputSource(warnings, audio.Input.Source, audio.Input.App);

        var capture = audio.Capture with
        {
            BufferSeconds = InRange(
                warnings,
                "audio.capture.bufferSeconds",
                audio.Capture.BufferSeconds,
                5,
                120,
                AudioCaptureConfiguration.DefaultBufferSeconds),
        };

        var vad = audio.Vad with
        {
            SpeechThresholdDbfs = InRange(
                warnings,
                "audio.vad.speechThresholdDbfs",
                audio.Vad.SpeechThresholdDbfs,
                -60,
                -20,
                AudioVadConfiguration.DefaultSpeechThresholdDbfs),
            EndSilenceMs = InRange(
                warnings,
                "audio.vad.endSilenceMs",
                audio.Vad.EndSilenceMs,
                200,
                1500,
                AudioVadConfiguration.DefaultEndSilenceMs),
            FirstSegmentEndSilenceMs = InRange(
                warnings,
                "audio.vad.firstSegmentEndSilenceMs",
                audio.Vad.FirstSegmentEndSilenceMs,
                100,
                500,
                AudioVadConfiguration.DefaultFirstSegmentEndSilenceMs),
            MaxSegmentMs = InRange(
                warnings,
                "audio.vad.maxSegmentMs",
                audio.Vad.MaxSegmentMs,
                3000,
                30000,
                AudioVadConfiguration.DefaultMaxSegmentMs),
            MinSpeechMs = InRange(
                warnings,
                "audio.vad.minSpeechMs",
                audio.Vad.MinSpeechMs,
                100,
                1000,
                AudioVadConfiguration.DefaultMinSpeechMs),
            PreRollMs = InRange(
                warnings,
                "audio.vad.preRollMs",
                audio.Vad.PreRollMs,
                0,
                500,
                AudioVadConfiguration.DefaultPreRollMs),
            SilenceGateDbfs = InRange(
                warnings,
                "audio.vad.silenceGateDbfs",
                audio.Vad.SilenceGateDbfs,
                -60,
                -20,
                AudioVadConfiguration.DefaultSilenceGateDbfs),
            SilenceGateHoldMs = InRange(
                warnings,
                "audio.vad.silenceGateHoldMs",
                audio.Vad.SilenceGateHoldMs,
                1000,
                30000,
                AudioVadConfiguration.DefaultSilenceGateHoldMs),
        };

        var output = audio.Output with
        {
            Volume = InRange(warnings, "audio.output.volume", audio.Output.Volume, 0, 1, AudioOutputConfiguration.DefaultVolume),
            BacklogMaxAudioMs = InRange(
                warnings,
                "audio.output.backlogMaxAudioMs",
                audio.Output.BacklogMaxAudioMs,
                1000,
                15000,
                AudioOutputConfiguration.DefaultBacklogMaxAudioMs),
            BacklogMaxSegments = InRange(
                warnings,
                "audio.output.backlogMaxSegments",
                audio.Output.BacklogMaxSegments,
                1,
                10,
                AudioOutputConfiguration.DefaultBacklogMaxSegments),
            Ducking = ValidateDucking(warnings, audio.Output.Ducking),
            ChannelBias = ValidateChannelBias(warnings, audio.Output.ChannelBias),
        };

        var echo = audio.Echo with
        {
            WindowLeadGuardMs = InRange(
                warnings,
                "audio.echo.windowLeadGuardMs",
                audio.Echo.WindowLeadGuardMs,
                0,
                1000,
                AudioEchoConfiguration.DefaultWindowLeadGuardMs),
            WindowTailGuardMs = InRange(
                warnings,
                "audio.echo.windowTailGuardMs",
                audio.Echo.WindowTailGuardMs,
                0,
                2000,
                AudioEchoConfiguration.DefaultWindowTailGuardMs),
            TextSimilarityThreshold = InRange(
                warnings,
                "audio.echo.textSimilarityThreshold",
                audio.Echo.TextSimilarityThreshold,
                0.5,
                1.0,
                AudioEchoConfiguration.DefaultTextSimilarityThreshold),
            TextLookbackMs = InRange(
                warnings,
                "audio.echo.textLookbackMs",
                audio.Echo.TextLookbackMs,
                1000,
                60000,
                AudioEchoConfiguration.DefaultTextLookbackMs),
        };

        return new ConfigurationValidationResult(
            configuration with
            {
                Providers = providers with { Asr = asr, Mt = providers.Mt with { ContextSegments = contextSegments }, Tts = tts },
                Audio = audio with
                {
                    Input = audio.Input with { Source = inputSource },
                    Capture = capture,
                    Vad = vad,
                    Output = output,
                    Echo = echo,
                },
            },
            warnings);
    }

    /// <summary>采集音源只接受 system / microphone / app（FR-106）；app 缺目标应用时回退系统混音。</summary>
    private static string ResolveInputSource(List<ConfigurationWarning> warnings, string? source, string? app)
    {
        if (string.Equals(source, "system", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, "microphone", StringComparison.OrdinalIgnoreCase))
        {
            return source!.ToLowerInvariant();
        }

        if (string.Equals(source, "app", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(app))
            {
                warnings.Add(Warning(
                    "audio.input.app",
                    $"audio.input.source=app 但 audio.input.app 为空，已回退默认 {AudioInputConfiguration.DefaultSource}；"
                    + "在设置里填上目标应用（例如 msedge）并保存即可。"));
                return AudioInputConfiguration.DefaultSource;
            }

            return "app";
        }

        warnings.Add(Warning(
            "audio.input.source",
            $"audio.input.source 取值为 {source}，只支持 system / microphone / app，已回退默认 {AudioInputConfiguration.DefaultSource}。"));
        return AudioInputConfiguration.DefaultSource;
    }

    /// <summary>声道偏置只接受 off / left / right；未知值回退 off。</summary>
    private static string ValidateChannelBias(List<ConfigurationWarning> warnings, string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return AudioOutputConfiguration.DefaultChannelBias;
        }

        if (normalized is "off" or "left" or "right")
        {
            return normalized;
        }

        warnings.Add(Warning(
            "audio.output.channelBias",
            $"audio.output.channelBias 取值为 {value}，只支持 off / left / right，已回退默认 {AudioOutputConfiguration.DefaultChannelBias}。"));
        return AudioOutputConfiguration.DefaultChannelBias;
    }

    /// <summary>Q-06：播报时处理原声的方式只接受 off / duck / mute；未知值回退 off（不改变现状）。</summary>
    private static string ValidateDucking(List<ConfigurationWarning> warnings, string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "off" or "duck" or "mute")
        {
            return normalized;
        }

        if (normalized.Length > 0)
        {
            warnings.Add(Warning(
                "audio.output.ducking",
                $"audio.output.ducking 取值为 {value}，只支持 off / duck / mute，已回退默认 {AudioOutputConfiguration.DefaultDucking}。"));
        }

        return AudioOutputConfiguration.DefaultDucking;
    }

    private static int InRange(
        List<ConfigurationWarning> warnings,
        string key,
        int value,
        int min,
        int max,
        int fallback)
    {
        if (value >= min && value <= max)
        {
            return value;
        }

        warnings.Add(Warning(key, $"{key} 取值为 {value}，超出 {min}～{max}，已回退默认 {fallback}。"));
        return fallback;
    }

    private static double InRange(
        List<ConfigurationWarning> warnings,
        string key,
        double value,
        double min,
        double max,
        double fallback)
    {
        if (!double.IsNaN(value) && value >= min && value <= max)
        {
            return value;
        }

        warnings.Add(Warning(key, $"{key} 取值为 {value}，超出 {min}～{max}，已回退默认 {fallback}。"));
        return fallback;
    }

    private static void AddMissingKeyWarning(
        List<ConfigurationWarning> warnings,
        string key,
        string variable,
        ApiKeySource source)
    {
        if (source != ApiKeySource.NotConfigured)
        {
            return;
        }

        warnings.Add(Warning(key, $"{key} 未配置：配置文件与用户配置均为空，环境变量 {variable} 也未设置。"));
    }

    private static ConfigurationWarning Warning(string id, string message, bool requiresRestart = false) =>
        new(id, message, ConfigurationWarningKind.Configuration, requiresRestart);
}
