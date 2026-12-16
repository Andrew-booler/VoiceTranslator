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
        builder.MtType = ReadString(root, "providers", "mt", "type") ?? builder.MtType;
        builder.MtContextSegments = ReadInt32(root, "providers", "mt", "contextSegments") ?? builder.MtContextSegments;
        builder.TtsType = ReadString(root, "providers", "tts", "type") ?? builder.TtsType;
        builder.TtsVoice = ReadString(root, "providers", "tts", "voice") ?? builder.TtsVoice;
        builder.TtsSpeed = ReadDouble(root, "providers", "tts", "speed") ?? builder.TtsSpeed;
        builder.OutputDevice = ReadString(root, "audio", "output", "device") ?? builder.OutputDevice;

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
        public string AsrApiKey = string.Empty;
        public ApiKeySource AsrApiKeySource = ApiKeySource.NotConfigured;

        public string MtType = MtConfiguration.DefaultType;
        public int MtContextSegments = MtConfiguration.DefaultContextSegments;
        public string MtApiKey = string.Empty;
        public ApiKeySource MtApiKeySource = ApiKeySource.NotConfigured;

        public string TtsType = TtsConfiguration.DefaultType;
        public string TtsVoice = string.Empty;
        public double TtsSpeed = TtsConfiguration.DefaultSpeed;
        public string TtsApiKey = string.Empty;
        public ApiKeySource TtsApiKeySource = ApiKeySource.NotConfigured;

        public string OutputDevice = string.Empty;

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

            if (string.Equals(AsrType, "tencent", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(AsrAppId))
            {
                warnings.Add("providers.asr.appId 未配置：选用腾讯云 ASR（tencent）时必须提供应用 ID（阿里百炼不需要）。");
            }

            AddMissingKeyWarning(warnings, "providers.asr.apiKey", AsrApiKeyVariable, AsrApiKeySource);
            AddMissingKeyWarning(warnings, "providers.mt.apiKey", MtApiKeyVariable, MtApiKeySource);
            AddMissingKeyWarning(warnings, "providers.tts.apiKey", TtsApiKeyVariable, TtsApiKeySource);

            return new AppConfiguration
            {
                Providers = new ProvidersConfiguration
                {
                    Asr = new AsrConfiguration
                    {
                        Type = AsrType,
                        AppId = AsrAppId,
                        Endpoint = AsrEndpoint,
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
                        ApiKey = TtsApiKey,
                        ApiKeySource = TtsApiKeySource,
                    },
                },
                Audio = new AudioConfiguration
                {
                    Output = new AudioOutputConfiguration { Device = OutputDevice },
                },
            };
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
