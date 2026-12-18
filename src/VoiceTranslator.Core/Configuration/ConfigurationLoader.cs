using System.Text.Json;

namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 配置加载参数。默认值即生产路径；单元测试通过替换路径与环境变量读取器避免依赖本机状态。
/// </summary>
public sealed record ConfigurationLoadOptions
{
    /// <summary>仓库/运行时基础配置，随程序发布，只含键名与空值。</summary>
    public string BaseConfigurationPath { get; init; } = Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    /// <summary>用户配置，存放真实密钥，不在仓库内（NFR-08）。</summary>
    public string UserConfigurationPath { get; init; } = DefaultUserConfigurationPath();

    public Func<string, string?> ReadEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>%APPDATA%\VoiceTranslator\appsettings.Local.json。</summary>
    public static string DefaultUserConfigurationPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VoiceTranslator",
        "appsettings.Local.json");
}

/// <summary>
/// 加载结果。密钥值本身不进入任何日志或诊断输出，只暴露来源（NFR-08）。
/// </summary>
public sealed record ConfigurationLoadResult(
    AppConfiguration Configuration,
    IReadOnlyList<string> Warnings,
    string BaseConfigurationPath,
    string UserConfigurationPath,
    bool BaseFileLoaded,
    bool UserFileLoaded)
{
    public bool AllApiKeysConfigured => Configuration.Providers.Asr.HasApiKey
        && Configuration.Providers.Mt.HasApiKey
        && Configuration.Providers.Tts.HasApiKey;
}

/// <summary>
/// 配置加载器。覆盖顺序（低 → 高）：内置默认 → 仓库 appsettings.json → 环境变量 → 用户配置，
/// 即「用户配置 &gt; 环境变量 &gt; 内置默认」（模型与供应商 §5.1）。空值视为未提供，不覆盖上一层。
/// </summary>
public static class ConfigurationLoader
{
    public const string AsrApiKeyVariable = "VT_ASR_API_KEY";
    public const string MtApiKeyVariable = "VT_MT_API_KEY";
    public const string TtsApiKeyVariable = "VT_TTS_API_KEY";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static ConfigurationLoadResult Load(ConfigurationLoadOptions? options = null)
    {
        options ??= new ConfigurationLoadOptions();
        var warnings = new List<string>();
        var builder = new Builder();

        var baseFileLoaded = TryApplyFile(builder, options.BaseConfigurationPath, ApiKeySource.BaseFile, isRequired: true, warnings);
        ApplyEnvironment(builder, options.ReadEnvironmentVariable);
        var userFileLoaded = TryApplyFile(builder, options.UserConfigurationPath, ApiKeySource.UserFile, isRequired: false, warnings);

        return new ConfigurationLoadResult(
            builder.Build(warnings),
            warnings,
            options.BaseConfigurationPath,
            options.UserConfigurationPath,
            baseFileLoaded,
            userFileLoaded);
    }

    private static bool TryApplyFile(Builder builder, string path, ApiKeySource layer, bool isRequired, List<string> warnings)
    {
        var label = layer == ApiKeySource.UserFile ? "用户配置" : "基础配置";

        if (!File.Exists(path))
        {
            if (isRequired)
            {
                warnings.Add($"未找到{label} {path}，该层按内置默认处理。");
            }

            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
            ApplyJson(builder, document.RootElement, layer);
            return true;
        }
        catch (JsonException ex)
        {
            warnings.Add($"{label} {path} 解析失败，已回退该层：{ex.Message}");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{label} {path} 读取失败，已回退该层：{ex.Message}");
            return false;
        }
    }

    private static void ApplyJson(Builder builder, JsonElement root, ApiKeySource layer)
    {
        builder.AsrType = ReadString(root, "providers", "asr", "type") ?? builder.AsrType;
        builder.AsrAppId = ReadString(root, "providers", "asr", "appId") ?? builder.AsrAppId;
        builder.AsrEndpoint = ReadString(root, "providers", "asr", "endpoint") ?? builder.AsrEndpoint;
        builder.AsrMaxSentenceSilence = ReadInt32(root, "providers", "asr", "maxSentenceSilence") ?? builder.AsrMaxSentenceSilence;
        builder.AsrMaxUtteranceSeconds = ReadInt32(root, "providers", "asr", "maxUtteranceSeconds") ?? builder.AsrMaxUtteranceSeconds;
        builder.MtType = ReadString(root, "providers", "mt", "type") ?? builder.MtType;
        builder.MtContextSegments = ReadInt32(root, "providers", "mt", "contextSegments") ?? builder.MtContextSegments;
        builder.TtsType = ReadString(root, "providers", "tts", "type") ?? builder.TtsType;
        builder.TtsVoice = ReadString(root, "providers", "tts", "voice") ?? builder.TtsVoice;
        builder.TtsSpeed = ReadDouble(root, "providers", "tts", "speed") ?? builder.TtsSpeed;
        builder.TtsConcurrency = ReadInt32(root, "providers", "tts", "concurrency") ?? builder.TtsConcurrency;
        builder.OutputDevice = ReadString(root, "audio", "output", "device") ?? builder.OutputDevice;
        builder.OutputDucking = ReadString(root, "audio", "output", "ducking") ?? builder.OutputDucking;
        builder.OutputChannelBias = ReadString(root, "audio", "output", "channelBias") ?? builder.OutputChannelBias;

        builder.InputSource = ReadString(root, "audio", "input", "source") ?? builder.InputSource;
        builder.InputDevice = ReadString(root, "audio", "input", "device") ?? builder.InputDevice;
        builder.InputApp = ReadString(root, "audio", "input", "app") ?? builder.InputApp;
        builder.CaptureBufferSeconds = ReadInt32(root, "audio", "capture", "bufferSeconds") ?? builder.CaptureBufferSeconds;
        builder.VadSpeechThresholdDbfs = ReadDouble(root, "audio", "vad", "speechThresholdDbfs") ?? builder.VadSpeechThresholdDbfs;
        builder.VadEndSilenceMs = ReadInt32(root, "audio", "vad", "endSilenceMs") ?? builder.VadEndSilenceMs;
        builder.VadFirstSegmentEndSilenceMs = ReadInt32(root, "audio", "vad", "firstSegmentEndSilenceMs") ?? builder.VadFirstSegmentEndSilenceMs;
        builder.VadMaxSegmentMs = ReadInt32(root, "audio", "vad", "maxSegmentMs") ?? builder.VadMaxSegmentMs;
        builder.VadMinSpeechMs = ReadInt32(root, "audio", "vad", "minSpeechMs") ?? builder.VadMinSpeechMs;
        builder.VadPreRollMs = ReadInt32(root, "audio", "vad", "preRollMs") ?? builder.VadPreRollMs;
        builder.VadSilenceGateDbfs = ReadDouble(root, "audio", "vad", "silenceGateDbfs") ?? builder.VadSilenceGateDbfs;
        builder.VadSilenceGateHoldMs = ReadInt32(root, "audio", "vad", "silenceGateHoldMs") ?? builder.VadSilenceGateHoldMs;
        builder.OutputVolume = ReadDouble(root, "audio", "output", "volume") ?? builder.OutputVolume;
        builder.OutputMute = ReadBoolean(root, "audio", "output", "mute") ?? builder.OutputMute;
        builder.OutputSpeak = ReadBoolean(root, "audio", "output", "speak") ?? builder.OutputSpeak;
        builder.OutputBacklogMaxAudioMs = ReadInt32(root, "audio", "output", "backlogMaxAudioMs") ?? builder.OutputBacklogMaxAudioMs;
        builder.OutputBacklogMaxSegments = ReadInt32(root, "audio", "output", "backlogMaxSegments") ?? builder.OutputBacklogMaxSegments;
        builder.EchoEnabled = ReadBoolean(root, "audio", "echo", "enabled") ?? builder.EchoEnabled;
        builder.EchoWindowLeadGuardMs = ReadInt32(root, "audio", "echo", "windowLeadGuardMs") ?? builder.EchoWindowLeadGuardMs;
        builder.EchoWindowTailGuardMs = ReadInt32(root, "audio", "echo", "windowTailGuardMs") ?? builder.EchoWindowTailGuardMs;
        builder.EchoTextSimilarityThreshold = ReadDouble(root, "audio", "echo", "textSimilarityThreshold") ?? builder.EchoTextSimilarityThreshold;
        builder.EchoTextLookbackMs = ReadInt32(root, "audio", "echo", "textLookbackMs") ?? builder.EchoTextLookbackMs;

        builder.UiSubtitles = ReadString(root, "ui", "subtitles") ?? builder.UiSubtitles;
        builder.UiSourceLanguage = ReadString(root, "ui", "sourceLanguage") ?? builder.UiSourceLanguage;
        builder.UiSessionLog = ReadBoolean(root, "ui", "sessionLog") ?? builder.UiSessionLog;
        builder.DiagnosticsDebug = ReadBoolean(root, "diagnostics", "debug") ?? builder.DiagnosticsDebug;

        ApplyApiKey(ReadString(root, "providers", "asr", "apiKey"), layer, ref builder.AsrApiKey, ref builder.AsrApiKeySource);
        ApplyApiKey(ReadString(root, "providers", "mt", "apiKey"), layer, ref builder.MtApiKey, ref builder.MtApiKeySource);
        ApplyApiKey(ReadString(root, "providers", "tts", "apiKey"), layer, ref builder.TtsApiKey, ref builder.TtsApiKeySource);
    }

    private static void ApplyEnvironment(Builder builder, Func<string, string?> readEnvironmentVariable)
    {
        ApplyApiKey(Normalize(readEnvironmentVariable(AsrApiKeyVariable)), ApiKeySource.EnvironmentVariable, ref builder.AsrApiKey, ref builder.AsrApiKeySource);
        ApplyApiKey(Normalize(readEnvironmentVariable(MtApiKeyVariable)), ApiKeySource.EnvironmentVariable, ref builder.MtApiKey, ref builder.MtApiKeySource);
        ApplyApiKey(Normalize(readEnvironmentVariable(TtsApiKeyVariable)), ApiKeySource.EnvironmentVariable, ref builder.TtsApiKey, ref builder.TtsApiKeySource);
    }

    private static void ApplyApiKey(string? value, ApiKeySource layer, ref string target, ref ApiKeySource source)
    {
        if (Normalize(value) is not { } nonEmpty)
        {
            return;
        }

        target = nonEmpty;
        source = layer;
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadString(JsonElement root, params string[] path)
    {
        if (Navigate(root, path) is not { ValueKind: JsonValueKind.String } element)
        {
            return null;
        }

        return Normalize(element.GetString());
    }

    private static int? ReadInt32(JsonElement root, params string[] path)
    {
        if (Navigate(root, path) is not { ValueKind: JsonValueKind.Number } element)
        {
            return null;
        }

        return element.TryGetInt32(out var value) ? value : null;
    }

    private static double? ReadDouble(JsonElement root, params string[] path)
    {
        if (Navigate(root, path) is not { ValueKind: JsonValueKind.Number } element)
        {
            return null;
        }

        return element.TryGetDouble(out var value) ? value : null;
    }

    private static bool? ReadBoolean(JsonElement root, params string[] path)
    {
        if (Navigate(root, path) is not { } element)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static JsonElement? Navigate(JsonElement root, params string[] path)
    {
        var current = root;

        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out var next))
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    /// <summary>分层叠加的可变中间态；只有 Build 之后才产生对外快照。</summary>
    private sealed class Builder
    {
        public string AsrType = AsrConfiguration.DefaultType;
        public string AsrAppId = string.Empty;
        public string AsrEndpoint = AsrConfiguration.DefaultEndpoint;
        public int AsrMaxSentenceSilence = AsrConfiguration.DefaultMaxSentenceSilence;
        public int AsrMaxUtteranceSeconds = AsrConfiguration.DefaultMaxUtteranceSeconds;
        public string AsrApiKey = string.Empty;
        public ApiKeySource AsrApiKeySource = ApiKeySource.NotConfigured;

        public string MtType = MtConfiguration.DefaultType;
        public int MtContextSegments = MtConfiguration.DefaultContextSegments;
        public string MtApiKey = string.Empty;
        public ApiKeySource MtApiKeySource = ApiKeySource.NotConfigured;

        public string TtsType = TtsConfiguration.DefaultType;
        public string TtsVoice = string.Empty;
        public double TtsSpeed = TtsConfiguration.DefaultSpeed;
        public int TtsConcurrency = TtsConfiguration.DefaultConcurrency;
        public string TtsApiKey = string.Empty;
        public ApiKeySource TtsApiKeySource = ApiKeySource.NotConfigured;

        public string OutputDevice = string.Empty;
        public string OutputDucking = AudioOutputConfiguration.DefaultDucking;
        public string OutputChannelBias = AudioOutputConfiguration.DefaultChannelBias;

        public string InputSource = AudioInputConfiguration.DefaultSource;
        public string InputDevice = AudioInputConfiguration.DefaultDevice;
        public string InputApp = AudioInputConfiguration.DefaultApp;
        public int CaptureBufferSeconds = AudioCaptureConfiguration.DefaultBufferSeconds;
        public double VadSpeechThresholdDbfs = AudioVadConfiguration.DefaultSpeechThresholdDbfs;
        public int VadEndSilenceMs = AudioVadConfiguration.DefaultEndSilenceMs;
        public int VadFirstSegmentEndSilenceMs = AudioVadConfiguration.DefaultFirstSegmentEndSilenceMs;
        public int VadMaxSegmentMs = AudioVadConfiguration.DefaultMaxSegmentMs;
        public int VadMinSpeechMs = AudioVadConfiguration.DefaultMinSpeechMs;
        public int VadPreRollMs = AudioVadConfiguration.DefaultPreRollMs;
        public double VadSilenceGateDbfs = AudioVadConfiguration.DefaultSilenceGateDbfs;
        public int VadSilenceGateHoldMs = AudioVadConfiguration.DefaultSilenceGateHoldMs;
        public double OutputVolume = AudioOutputConfiguration.DefaultVolume;
        public bool OutputMute = AudioOutputConfiguration.DefaultMute;
        public bool OutputSpeak = AudioOutputConfiguration.DefaultSpeak;
        public int OutputBacklogMaxAudioMs = AudioOutputConfiguration.DefaultBacklogMaxAudioMs;
        public int OutputBacklogMaxSegments = AudioOutputConfiguration.DefaultBacklogMaxSegments;
        public bool EchoEnabled = AudioEchoConfiguration.DefaultEnabled;
        public int EchoWindowLeadGuardMs = AudioEchoConfiguration.DefaultWindowLeadGuardMs;
        public int EchoWindowTailGuardMs = AudioEchoConfiguration.DefaultWindowTailGuardMs;
        public double EchoTextSimilarityThreshold = AudioEchoConfiguration.DefaultTextSimilarityThreshold;
        public int EchoTextLookbackMs = AudioEchoConfiguration.DefaultTextLookbackMs;

        public string UiSubtitles = UiConfiguration.DefaultSubtitles.ToConfigurationValue();
        public string UiSourceLanguage = UiConfiguration.DefaultSourceLanguage.ToConfigurationValue();
        public bool UiSessionLog = UiConfiguration.DefaultSessionLog;

        public bool DiagnosticsDebug = DiagnosticsConfiguration.DefaultDebug;

        public AppConfiguration Build(List<string> warnings)
        {
            var speed = TtsSpeed;
            if (double.IsNaN(speed) || speed <= 0)
            {
                warnings.Add($"providers.tts.speed 取值为 {TtsSpeed}，不是有效语速，已回退默认 {TtsConfiguration.DefaultSpeed}。");
                speed = TtsConfiguration.DefaultSpeed;
            }

            var contextSegments = MtContextSegments;
            if (contextSegments < 0)
            {
                warnings.Add($"providers.mt.contextSegments 取值为 {contextSegments}，不能为负，已回退默认 {MtConfiguration.DefaultContextSegments}。");
                contextSegments = MtConfiguration.DefaultContextSegments;
            }

            var ttsConcurrency = InRange(
                warnings, "providers.tts.concurrency", TtsConcurrency, 1, 2, TtsConfiguration.DefaultConcurrency);

            var maxSentenceSilence = InRange(
                warnings, "providers.asr.maxSentenceSilence", AsrMaxSentenceSilence, 200, 6000, AsrConfiguration.DefaultMaxSentenceSilence);
            var maxUtteranceSeconds = InRange(
                warnings, "providers.asr.maxUtteranceSeconds", AsrMaxUtteranceSeconds, 3, 30, AsrConfiguration.DefaultMaxUtteranceSeconds);

            if (string.Equals(AsrType, "tencent", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(AsrAppId))
            {
                warnings.Add("providers.asr.appId 未配置：选用腾讯云 ASR（tencent）时必须提供应用 ID（阿里百炼不需要）。");
            }

            AddMissingKeyWarning(warnings, "providers.asr.apiKey", AsrApiKeyVariable, AsrApiKeySource);
            AddMissingKeyWarning(warnings, "providers.mt.apiKey", MtApiKeyVariable, MtApiKeySource);
            AddMissingKeyWarning(warnings, "providers.tts.apiKey", TtsApiKeyVariable, TtsApiKeySource);

            var inputSource = ValidateInputSource(warnings);
            var captureBufferSeconds = InRange(
                warnings, "audio.capture.bufferSeconds", CaptureBufferSeconds, 5, 120, AudioCaptureConfiguration.DefaultBufferSeconds);

            var vad = new AudioVadConfiguration
            {
                SpeechThresholdDbfs = InRange(
                    warnings, "audio.vad.speechThresholdDbfs", VadSpeechThresholdDbfs, -60, -20, AudioVadConfiguration.DefaultSpeechThresholdDbfs),
                EndSilenceMs = InRange(warnings, "audio.vad.endSilenceMs", VadEndSilenceMs, 200, 1500, AudioVadConfiguration.DefaultEndSilenceMs),
                FirstSegmentEndSilenceMs = InRange(
                    warnings, "audio.vad.firstSegmentEndSilenceMs", VadFirstSegmentEndSilenceMs, 100, 500, AudioVadConfiguration.DefaultFirstSegmentEndSilenceMs),
                MaxSegmentMs = InRange(warnings, "audio.vad.maxSegmentMs", VadMaxSegmentMs, 3000, 30000, AudioVadConfiguration.DefaultMaxSegmentMs),
                MinSpeechMs = InRange(warnings, "audio.vad.minSpeechMs", VadMinSpeechMs, 100, 1000, AudioVadConfiguration.DefaultMinSpeechMs),
                PreRollMs = InRange(warnings, "audio.vad.preRollMs", VadPreRollMs, 0, 500, AudioVadConfiguration.DefaultPreRollMs),
                SilenceGateDbfs = InRange(
                    warnings, "audio.vad.silenceGateDbfs", VadSilenceGateDbfs, -60, -20, AudioVadConfiguration.DefaultSilenceGateDbfs),
                SilenceGateHoldMs = InRange(
                    warnings, "audio.vad.silenceGateHoldMs", VadSilenceGateHoldMs, 1000, 30000, AudioVadConfiguration.DefaultSilenceGateHoldMs),
            };

            var output = new AudioOutputConfiguration
            {
                Device = OutputDevice,
                Volume = InRange(warnings, "audio.output.volume", OutputVolume, 0, 1, AudioOutputConfiguration.DefaultVolume),
                Mute = OutputMute,
                Speak = OutputSpeak,
                BacklogMaxAudioMs = InRange(
                    warnings, "audio.output.backlogMaxAudioMs", OutputBacklogMaxAudioMs, 1000, 15000, AudioOutputConfiguration.DefaultBacklogMaxAudioMs),
                BacklogMaxSegments = InRange(
                    warnings, "audio.output.backlogMaxSegments", OutputBacklogMaxSegments, 1, 10, AudioOutputConfiguration.DefaultBacklogMaxSegments),
                Ducking = ValidateDucking(warnings),
                ChannelBias = ValidateChannelBias(warnings),
            };

            var echo = new AudioEchoConfiguration
            {
                Enabled = EchoEnabled,
                WindowLeadGuardMs = InRange(
                    warnings, "audio.echo.windowLeadGuardMs", EchoWindowLeadGuardMs, 0, 1000, AudioEchoConfiguration.DefaultWindowLeadGuardMs),
                WindowTailGuardMs = InRange(
                    warnings, "audio.echo.windowTailGuardMs", EchoWindowTailGuardMs, 0, 2000, AudioEchoConfiguration.DefaultWindowTailGuardMs),
                TextSimilarityThreshold = InRange(
                    warnings, "audio.echo.textSimilarityThreshold", EchoTextSimilarityThreshold, 0.5, 1.0, AudioEchoConfiguration.DefaultTextSimilarityThreshold),
                TextLookbackMs = InRange(
                    warnings, "audio.echo.textLookbackMs", EchoTextLookbackMs, 1000, 60000, AudioEchoConfiguration.DefaultTextLookbackMs),
            };

            var subtitles = UiConfiguration.DefaultSubtitles;
            if (!SubtitleModeExtensions.TryParse(UiSubtitles, out var parsedSubtitles))
            {
                warnings.Add(
                    $"ui.subtitles 取值为 {UiSubtitles}，只支持 off / translation / bilingual，"
                    + $"已回退默认 {UiConfiguration.DefaultSubtitles.ToConfigurationValue()}。");
            }
            else
            {
                subtitles = parsedSubtitles;
            }

            // 解析失败时不能用 TryParse 的 out 值（它总是回填 zh），否则「已回退默认」的提示与真实取值不一致。
            var sourceLanguage = UiConfiguration.DefaultSourceLanguage;
            if (!LanguageConfigurationExtensions.TryParse(UiSourceLanguage, out var parsedLanguage))
            {
                warnings.Add(
                    $"ui.sourceLanguage 取值为 {UiSourceLanguage}，只支持 zh / en，"
                    + $"已回退默认 {UiConfiguration.DefaultSourceLanguage.ToConfigurationValue()}。");
            }
            else
            {
                sourceLanguage = parsedLanguage;
            }

            return new AppConfiguration
            {
                Providers = new ProvidersConfiguration
                {
                    Asr = new AsrConfiguration
                    {
                        Type = AsrType,
                        AppId = AsrAppId,
                        Endpoint = AsrEndpoint,
                        MaxSentenceSilence = maxSentenceSilence,
                        MaxUtteranceSeconds = maxUtteranceSeconds,
                        ApiKey = AsrApiKey,
                        ApiKeySource = AsrApiKeySource,
                    },
                    Mt = new MtConfiguration
                    {
                        Type = MtType,
                        ContextSegments = contextSegments,
                        ApiKey = MtApiKey,
                        ApiKeySource = MtApiKeySource,
                    },
                    Tts = new TtsConfiguration
                    {
                        Type = TtsType,
                        Voice = TtsVoice,
                        Speed = speed,
                        Concurrency = ttsConcurrency,
                        ApiKey = TtsApiKey,
                        ApiKeySource = TtsApiKeySource,
                    },
                },
                Audio = new AudioConfiguration
                {
                    Input = new AudioInputConfiguration { Source = inputSource, Device = InputDevice, App = InputApp },
                    Capture = new AudioCaptureConfiguration { BufferSeconds = captureBufferSeconds },
                    Vad = vad,
                    Output = output,
                    Echo = echo,
                },
                Ui = new UiConfiguration
                {
                    Subtitles = subtitles,
                    SourceLanguage = sourceLanguage,
                    SessionLog = UiSessionLog,
                },
                Diagnostics = new DiagnosticsConfiguration { Debug = DiagnosticsDebug },
            };
        }

        /// <summary>声道偏置只接受 off / left / right；未知值回退 off。</summary>
        private string ValidateChannelBias(List<string> warnings)
        {
            var value = (OutputChannelBias ?? string.Empty).Trim().ToLowerInvariant();
            if (value.Length == 0)
            {
                return AudioOutputConfiguration.DefaultChannelBias;
            }

            if (value is "off" or "left" or "right")
            {
                return value;
            }

            warnings.Add($"audio.output.channelBias 取值为 {OutputChannelBias}，只支持 off / left / right，已回退默认 {AudioOutputConfiguration.DefaultChannelBias}。");
            return AudioOutputConfiguration.DefaultChannelBias;
        }

        /// <summary>Q-06：播报时处理原声的方式只接受 off / duck / mute；未知值回退 off（不改变现状）。</summary>
        private string ValidateDucking(List<string> warnings)
        {
            var value = (OutputDucking ?? string.Empty).Trim().ToLowerInvariant();
            if (value is "off" or "duck" or "mute")
            {
                return value;
            }

            if (value.Length > 0)
            {
                warnings.Add($"audio.output.ducking 取值为 {OutputDucking}，只支持 off / duck / mute，已回退默认 {AudioOutputConfiguration.DefaultDucking}。");
            }

            return AudioOutputConfiguration.DefaultDucking;
        }

        /// <summary>采集音源只接受 system / microphone / app（FR-106）；app 缺目标应用时回退系统混音。</summary>
        private string ValidateInputSource(List<string> warnings)
        {
            if (string.Equals(InputSource, "system", StringComparison.OrdinalIgnoreCase)
                || string.Equals(InputSource, "microphone", StringComparison.OrdinalIgnoreCase))
            {
                return InputSource.ToLowerInvariant();
            }

            if (string.Equals(InputSource, "app", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(InputApp))
                {
                    warnings.Add($"audio.input.source=app 但 audio.input.app 为空，已回退默认 {AudioInputConfiguration.DefaultSource}。");
                    return AudioInputConfiguration.DefaultSource;
                }

                return "app";
            }

            warnings.Add($"audio.input.source 取值为 {InputSource}，只支持 system / microphone / app，已回退默认 {AudioInputConfiguration.DefaultSource}。");
            return AudioInputConfiguration.DefaultSource;
        }

        private static int InRange(List<string> warnings, string key, int value, int min, int max, int fallback)
        {
            if (value >= min && value <= max)
            {
                return value;
            }

            warnings.Add($"{key} 取值为 {value}，超出 {min}～{max}，已回退默认 {fallback}。");
            return fallback;
        }

        private static double InRange(List<string> warnings, string key, double value, double min, double max, double fallback)
        {
            if (!double.IsNaN(value) && value >= min && value <= max)
            {
                return value;
            }

            warnings.Add($"{key} 取值为 {value}，超出 {min}～{max}，已回退默认 {fallback}。");
            return fallback;
        }

        private static void AddMissingKeyWarning(List<string> warnings, string key, string variable, ApiKeySource source)
        {
            if (source != ApiKeySource.NotConfigured)
            {
                return;
            }

            warnings.Add($"{key} 未配置：配置文件与用户配置均为空，环境变量 {variable} 也未设置。");
        }
    }
}
