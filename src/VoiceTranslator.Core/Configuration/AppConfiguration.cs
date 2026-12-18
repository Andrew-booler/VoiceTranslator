using VoiceTranslator.Core.Pipeline;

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

    /// <summary>
    /// 提前送翻的服务端断句静音阈值（<c>max_sentence_silence</c>）默认值。
    /// 300/400/500ms 对比实验（2026-12-18）里 400ms 的分段译文与整段持平、提前量约 7.4s，
    /// 300ms 过切、500ms 接近整段，详见 docs/实施记录。
    /// </summary>
    public const int DefaultMaxSentenceSilence = 400;

    /// <summary>提前送翻的音频级上限默认值（秒）：累计音频满该时长仍无终结事件就强制截断。</summary>
    public const int DefaultMaxUtteranceSeconds = 10;

    /// <summary>aliyun（Fun-ASR realtime）/ tencent / stub。</summary>
    public string Type { get; init; } = DefaultType;

    /// <summary>腾讯云 ASR 需要的应用 ID；阿里百炼不需要。不是密钥，允许写进配置文件。</summary>
    public string AppId { get; init; } = string.Empty;

    /// <summary>端点覆盖；空串表示使用适配器内置的官方默认端点。</summary>
    public string Endpoint { get; init; } = DefaultEndpoint;

    /// <summary>
    /// 服务端断句静音阈值（提前送翻）：它就是「送翻信号」的产生条件，200–6000ms。
    /// 逐段识别（tencent / stub / 本地切段路径）不使用该值。
    /// </summary>
    public int MaxSentenceSilence { get; init; } = DefaultMaxSentenceSilence;

    /// <summary>提前送翻的音频级上限（秒）：3–30，默认 10。</summary>
    public int MaxUtteranceSeconds { get; init; } = DefaultMaxUtteranceSeconds;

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

    /// <summary>合成并发，默认 1 路（docs/翻译流水线设计.md §2.2：2 路需要 2 个客户端实例 / 2 条连接）。</summary>
    public const int DefaultConcurrency = 1;

    public string Type { get; init; } = DefaultType;

    /// <summary>音色；空串表示使用供应商默认音色（FR-402 音色待定）。</summary>
    public string Voice { get; init; } = string.Empty;

    public double Speed { get; init; } = DefaultSpeed;

    /// <summary>合成并发路数，范围 1～2；即合成客户端池大小，默认关闭 2 路。</summary>
    public int Concurrency { get; init; } = DefaultConcurrency;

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

/// <summary>采集输入配置，键名前缀 audio.input（docs/音频链路设计.md §8）。</summary>
public sealed record AudioInputConfiguration
{
    public const string DefaultSource = "system";

    public const string DefaultDevice = "";

    public const string DefaultApp = "";

    /// <summary>system（系统混音）/ microphone（麦克风）/ app（指定应用的进程级环回，FR-106）。</summary>
    public string Source { get; init; } = DefaultSource;

    /// <summary>设备友好名；空串表示跟随系统默认设备。</summary>
    public string Device { get; init; } = DefaultDevice;

    /// <summary>
    /// 指定应用的进程名（如 msedge）或 pid；仅 <see cref="Source"/> 为 app 时生效。
    /// 进程环回包含目标进程树（含其子进程），见 docs/音频链路设计.md §1。
    /// </summary>
    public string App { get; init; } = DefaultApp;
}

/// <summary>采集缓冲配置，键名前缀 audio.capture（docs/音频链路设计.md §3）。</summary>
public sealed record AudioCaptureConfiguration
{
    public const int DefaultBufferSeconds = 30;

    /// <summary>采集环形缓冲时长，范围 5～120 秒。</summary>
    public int BufferSeconds { get; init; } = DefaultBufferSeconds;
}

/// <summary>VAD 切句与静音门限配置，键名前缀 audio.vad（docs/音频链路设计.md §4、§8）。</summary>
public sealed record AudioVadConfiguration
{
    public const double DefaultSpeechThresholdDbfs = -45;
    public const int DefaultEndSilenceMs = 500;
    public const int DefaultFirstSegmentEndSilenceMs = 300;
    public const int DefaultMaxSegmentMs = 15000;
    public const int DefaultMinSpeechMs = 300;
    public const int DefaultPreRollMs = 200;
    public const double DefaultSilenceGateDbfs = -50;
    public const int DefaultSilenceGateHoldMs = 3000;

    public double SpeechThresholdDbfs { get; init; } = DefaultSpeechThresholdDbfs;

    public int EndSilenceMs { get; init; } = DefaultEndSilenceMs;

    public int FirstSegmentEndSilenceMs { get; init; } = DefaultFirstSegmentEndSilenceMs;

    public int MaxSegmentMs { get; init; } = DefaultMaxSegmentMs;

    public int MinSpeechMs { get; init; } = DefaultMinSpeechMs;

    public int PreRollMs { get; init; } = DefaultPreRollMs;

    public double SilenceGateDbfs { get; init; } = DefaultSilenceGateDbfs;

    public int SilenceGateHoldMs { get; init; } = DefaultSilenceGateHoldMs;
}

/// <summary>播报时压低/静音原声的作用对象（Q-06，2026-12-18 修订：端点 → 音频会话）。</summary>
public enum AudioDuckTarget
{
    /// <summary>不处理：原声与译文叠加（ducking=off、未播报或麦克风音源）。</summary>
    None,

    /// <summary>系统混音音源：压低/静音除本应用外的其它应用音频会话（原声就在这些会话里）。</summary>
    OtherApplications,

    /// <summary>指定应用音源：压低/静音目标应用（含同名子进程）的音频会话。</summary>
    TargetApplication,
}

/// <summary>译文输出音频配置，键名前缀 audio.output（docs/音频链路设计.md §5、§8）。</summary>
public sealed record AudioOutputConfiguration
{
    public const string DefaultDevice = "";

    public const double DefaultVolume = 1.0;
    public const bool DefaultMute = false;

    /// <summary>默认不播报（2026-12-18 用户定：先只出字幕，需要时在主界面打开「播报译文」）。</summary>
    public const bool DefaultSpeak = false;
    public const int DefaultBacklogMaxAudioMs = 5000;
    public const int DefaultBacklogMaxSegments = 3;

    /// <summary>播放设备 ID 或名称；空串表示系统默认设备（FR-403）。</summary>
    public string Device { get; init; } = DefaultDevice;

    /// <summary>播放音量，范围 0～1，立即生效（FR-403）。</summary>
    public double Volume { get; init; } = DefaultVolume;

    /// <summary>静音开关，立即生效（FR-403）：静音时仍照常消费队列，只写静音。</summary>
    public bool Mute { get; init; } = DefaultMute;

    /// <summary>
    /// 是否播报译文音频；false 即不播报模式（FR-407）：跳过 TTS 合成、不产生 TTS 费用与播放延迟，只输出字幕。
    /// 默认不播报（2026-12-18 用户定，修订 D-17「播报默认开启」），下次会话生效。
    /// </summary>
    public bool Speak { get; init; } = DefaultSpeak;

    /// <summary>待播累计音频上限（毫秒），下次会话生效（FR-404）。</summary>
    public int BacklogMaxAudioMs { get; init; } = DefaultBacklogMaxAudioMs;

    /// <summary>待播段数上限，下次会话生效（FR-404）。</summary>
    public int BacklogMaxSegments { get; init; } = DefaultBacklogMaxSegments;

    public const string DefaultDucking = "off";

    /// <summary>
    /// Q-06：播报译文时如何处理原声——off（不处理，原声与译文叠加，默认）/ duck（音量压到 25%）/
    /// mute（静音）。作用对象由 <see cref="ResolveDuckTarget"/> 决定：系统混音音源压/静音**其它应用**的
    /// 音频会话，指定应用音源压/静音**目标应用**的音频会话；本应用播出的译文不参与（否则会把自己也静音）。
    /// 代价：静音期间该音源的音频不再进入采集（原设计取舍，可能漏识别）。下次会话生效。
    /// </summary>
    public string Ducking { get; init; } = DefaultDucking;

    /// <summary>
    /// 解析「播报时原声处理」的作用对象（2026-12-18 修订）：端点级压低/静音会把本应用译文一起静音，
    /// 且对指定应用音源完全无效（端点不是它）。因此改为按**音频会话**作用：
    /// 系统混音压/静音除本应用外的其它会话，指定应用压/静音目标应用的会话，麦克风不处理（原声是空气声）。
    /// </summary>
    public static AudioDuckTarget ResolveDuckTarget(string? inputSource, bool speak, string? ducking)
    {
        if (!speak
            || string.IsNullOrWhiteSpace(ducking)
            || string.Equals(ducking.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            return AudioDuckTarget.None;
        }

        var source = inputSource?.Trim();
        if (string.Equals(source, "app", StringComparison.OrdinalIgnoreCase))
        {
            return AudioDuckTarget.TargetApplication;
        }

        return string.Equals(source, "microphone", StringComparison.OrdinalIgnoreCase)
            ? AudioDuckTarget.None
            : AudioDuckTarget.OtherApplications;
    }

    public const string DefaultChannelBias = "off";

    /// <summary>
    /// 播报声道偏置：off（左右都放译文，默认）/ left / right——把本应用播出的译文单声道化后只放到一侧，
    /// 便于「原声在一侧、译文在另一侧」的内容分辨。只影响本应用播出的译文，**不改变**系统原声与其它应用的声道；
    /// 设备不足双声道时降级为正常输出。完整分离需虚拟声卡/APO，不在支持范围。下次会话生效。
    /// </summary>
    public string ChannelBias { get; init; } = DefaultChannelBias;
}

/// <summary>回声抑制配置，键名前缀 audio.echo（docs/音频链路设计.md §6、§8）。</summary>
public sealed record AudioEchoConfiguration
{
    public const bool DefaultEnabled = true;
    public const int DefaultWindowLeadGuardMs = 100;
    public const int DefaultWindowTailGuardMs = 500;
    public const double DefaultTextSimilarityThreshold = 0.8;
    public const int DefaultTextLookbackMs = 15000;

    /// <summary>是否启用回声抑制，立即生效（FR-107）。</summary>
    public bool Enabled { get; init; } = DefaultEnabled;

    public int WindowLeadGuardMs { get; init; } = DefaultWindowLeadGuardMs;

    public int WindowTailGuardMs { get; init; } = DefaultWindowTailGuardMs;

    public double TextSimilarityThreshold { get; init; } = DefaultTextSimilarityThreshold;

    /// <summary>已播文本参与比对的回溯时长（毫秒）。</summary>
    public int TextLookbackMs { get; init; } = DefaultTextLookbackMs;
}

public sealed record AudioConfiguration
{
    public AudioInputConfiguration Input { get; init; } = new();

    public AudioCaptureConfiguration Capture { get; init; } = new();

    public AudioVadConfiguration Vad { get; init; } = new();

    public AudioOutputConfiguration Output { get; init; } = new();

    public AudioEchoConfiguration Echo { get; init; } = new();
}

/// <summary>字幕显示模式（D-05、FR-505）：关闭 / 仅译文 / 双语。默认仅译文（界面默认，与 Q-06 的原声叠加问题无关）。</summary>
public enum SubtitleMode
{
    /// <summary>不显示字幕。</summary>
    Off,

    /// <summary>只显示译文（界面默认）。</summary>
    TranslationOnly,

    /// <summary>原文与译文同时显示。</summary>
    Bilingual,
}

public static class SubtitleModeExtensions
{
    public static string ToDisplayName(this SubtitleMode mode) => mode switch
    {
        SubtitleMode.Off => "关闭",
        SubtitleMode.TranslationOnly => "仅译文",
        SubtitleMode.Bilingual => "双语",
        _ => "仅译文",
    };

    /// <summary>写回配置文件时使用的取值。</summary>
    public static string ToConfigurationValue(this SubtitleMode mode) => mode switch
    {
        SubtitleMode.Off => "off",
        SubtitleMode.TranslationOnly => "translation",
        SubtitleMode.Bilingual => "bilingual",
        _ => "translation",
    };

    public static bool TryParse(string? value, out SubtitleMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "off":
                mode = SubtitleMode.Off;
                return true;
            case "translation":
            case "translated":
            case "only-translation":
                mode = SubtitleMode.TranslationOnly;
                return true;
            case "bilingual":
            case "both":
                mode = SubtitleMode.Bilingual;
                return true;
            default:
                mode = SubtitleMode.TranslationOnly;
                return false;
        }
    }
}

/// <summary>界面偏好配置，键名前缀 ui（D-05、FR-505）。</summary>
public sealed record UiConfiguration
{
    public const SubtitleMode DefaultSubtitles = SubtitleMode.TranslationOnly;

    /// <summary>默认英→中（2026-12-18 用户定：把外语翻成中文是主场景），修订 D-04 的中→英默认。</summary>
    public const Language DefaultSourceLanguage = Language.En;

    public const bool DefaultSessionLog = true;

    /// <summary>字幕显示模式，下次会话生效（FR-505）。</summary>
    public SubtitleMode Subtitles { get; init; } = DefaultSubtitles;

    /// <summary>源语言，决定固定语言对（英→中 / 中→英），默认英→中；下次会话生效（D-04）。</summary>
    public Language SourceLanguage { get; init; } = DefaultSourceLanguage;

    /// <summary>是否在停止时保存会话记录（FR-506）；关闭后不产生记录文件。下次会话生效。</summary>
    public bool SessionLog { get; init; } = DefaultSessionLog;
}

public static class LanguageConfigurationExtensions
{
    public static string ToConfigurationValue(this Language language) => language == Language.En ? "en" : "zh";

    public static bool TryParse(string? value, out Language language)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "zh":
            case "zh-cn":
            case "chinese":
                language = Language.Zh;
                return true;
            case "en":
            case "en-us":
            case "english":
                language = Language.En;
                return true;
            default:
                language = Language.Zh;
                return false;
        }
    }
}

/// <summary>
/// 诊断与日志配置，键名前缀 diagnostics：
/// <c>diagnostics.debug</c> 为运行时日志总开关，默认关闭；命令行 <c>--debug</c> 与环境变量 <c>VT_DEBUG</c> 可覆盖。
/// </summary>
public sealed record DiagnosticsConfiguration
{
    public const bool DefaultDebug = false;

    /// <summary>是否启用 debug 模式（写运行日志）。命令行与环境变量优先于本键。</summary>
    public bool Debug { get; init; } = DefaultDebug;
}

/// <summary>应用配置快照。只承载已确认的配置键（模型与供应商 §5.1），不含任何真实密钥。</summary>
public sealed record AppConfiguration
{
    public ProvidersConfiguration Providers { get; init; } = new();

    public AudioConfiguration Audio { get; init; } = new();

    public UiConfiguration Ui { get; init; } = new();

    public DiagnosticsConfiguration Diagnostics { get; init; } = new();

    /// <summary>全部取内置默认值，用于配置文件缺失或损坏时的回退。</summary>
    public static AppConfiguration Default { get; } = new();
}
