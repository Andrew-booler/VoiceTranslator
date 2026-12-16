namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 密钥来源。只记录「从哪一层取到」，不记录密钥值本身（NFR-08）。
/// </summary>
public enum ApiKeySource
{
    /// <summary>各层都没有提供非空值。</summary>
    NotConfigured,

    /// <summary>代码内置默认值。</summary>
    BuiltInDefault,

    /// <summary>仓库内 appsettings.json。</summary>
    BaseFile,

    /// <summary>环境变量 VT_ASR_API_KEY / VT_MT_API_KEY / VT_TTS_API_KEY。</summary>
    EnvironmentVariable,

    /// <summary>用户配置 %APPDATA%\VoiceTranslator\appsettings.Local.json。</summary>
    UserFile,
}

public static class ApiKeySourceExtensions
{
    public static string ToDisplayName(this ApiKeySource source) => source switch
    {
        ApiKeySource.BuiltInDefault => "内置默认",
        ApiKeySource.BaseFile => "仓库配置",
        ApiKeySource.EnvironmentVariable => "环境变量",
        ApiKeySource.UserFile => "用户配置",
        _ => "未配置",
    };
}

/// <summary>ASR 配置，键名前缀 providers.asr（模型与供应商 §5.1）。主选阿里云 Fun-ASR realtime（D-12）。</summary>
public sealed record AsrConfiguration
{
    public const string DefaultType = "aliyun";

    public const string DefaultEndpoint = "";

    /// <summary>aliyun（Fun-ASR realtime）/ tencent / stub。</summary>
    public string Type { get; init; } = DefaultType;

    /// <summary>腾讯云 ASR 需要的应用 ID；阿里百炼不需要。不是密钥，允许写进配置文件。</summary>
    public string AppId { get; init; } = string.Empty;

    /// <summary>端点覆盖；空串表示使用适配器内置的官方默认端点。</summary>
    public string Endpoint { get; init; } = DefaultEndpoint;

    public string ApiKey { get; init; } = string.Empty;

    public ApiKeySource ApiKeySource { get; init; } = ApiKeySource.NotConfigured;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>翻译（MT）配置，键名前缀 providers.mt。</summary>
public sealed record MtConfiguration
{
    public const string DefaultType = "qwen-mt-flash";
    public const int DefaultContextSegments = 0;

    public string Type { get; init; } = DefaultType;

    /// <summary>P1 上下文携带的前序段数（FR-305）。</summary>
    public int ContextSegments { get; init; } = DefaultContextSegments;

    public string ApiKey { get; init; } = string.Empty;

    public ApiKeySource ApiKeySource { get; init; } = ApiKeySource.NotConfigured;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>TTS 配置，键名前缀 providers.tts。</summary>
public sealed record TtsConfiguration
{
    /// <summary>2026-12-16 实测可用：qwen-audio-3.1-tts-flash（原设计快照 qwen3-tts-flash-realtime 在该端点返回 InvalidParameter）。</summary>
    public const string DefaultType = "qwen-audio-3.1-tts-flash";

    public const double DefaultSpeed = 1.0;

    public string Type { get; init; } = DefaultType;

    /// <summary>音色；空串表示使用供应商默认音色（FR-402 音色待定）。</summary>
    public string Voice { get; init; } = string.Empty;

    public double Speed { get; init; } = DefaultSpeed;

    public string ApiKey { get; init; } = string.Empty;

    public ApiKeySource ApiKeySource { get; init; } = ApiKeySource.NotConfigured;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
}

public sealed record ProvidersConfiguration
{
    public AsrConfiguration Asr { get; init; } = new();

    public MtConfiguration Mt { get; init; } = new();

    public TtsConfiguration Tts { get; init; } = new();
}

/// <summary>译文输出音频配置，键名前缀 audio.output。</summary>
public sealed record AudioOutputConfiguration
{
    /// <summary>播放设备 ID 或名称；空串表示系统默认设备（FR-403）。</summary>
    public string Device { get; init; } = string.Empty;
}

public sealed record AudioConfiguration
{
    public AudioOutputConfiguration Output { get; init; } = new();
}

/// <summary>应用配置快照。只承载已确认的配置键（模型与供应商 §5.1），不含任何真实密钥。</summary>
public sealed record AppConfiguration
{
    public ProvidersConfiguration Providers { get; init; } = new();

    public AudioConfiguration Audio { get; init; } = new();

    /// <summary>全部取内置默认值，用于配置文件缺失或损坏时的回退。</summary>
    public static AppConfiguration Default { get; } = new();
}
