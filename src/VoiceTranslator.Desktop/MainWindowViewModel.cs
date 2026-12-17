using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;
using VoiceTranslator.Desktop.Session;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 主窗口视图模型（M3）：负责开始/停止会话、轮询会话快照刷新字幕与状态栏、提示失败与阶段暂停，
/// 并把界面设置写回用户配置（下次会话生效，FR-603）。管线与设备生命周期全部由 <see cref="VoiceSession"/> 托管。
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    private readonly ConfigurationLoadResult _loadResult;
    private readonly DispatcherTimer _pollTimer;
    private readonly SubtitleHistory _subtitleHistory = new();
    private readonly HashSet<string> _renderedSegments = new(StringComparer.Ordinal);

    private AppConfiguration _configuration;
    private VoiceSession? _session;
    private string? _startupAlert;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _canStart = true;

    [ObservableProperty]
    private bool _canStop;

    [ObservableProperty]
    private string _statusText = "空闲";

    [ObservableProperty]
    private string _statusBarText = string.Empty;

    [ObservableProperty]
    private string _subtitleText = string.Empty;

    [ObservableProperty]
    private string _alertText = string.Empty;

    [ObservableProperty]
    private bool _hasAlert;

    [ObservableProperty]
    private string _settingsHint = "设置保存后写入用户配置，下次会话生效（FR-603）；字幕模式切换对之后到达的字幕立即生效。";

    [ObservableProperty]
    private ChoiceOption _inputSourceOption = new("system", "系统混音（WASAPI Loopback）");

    [ObservableProperty]
    private ChoiceOption _languageOption = new("zh", "中 → 英");

    [ObservableProperty]
    private ChoiceOption _subtitleModeOption = new("translation", "仅译文");

    [ObservableProperty]
    private double _volume = 1.0;

    [ObservableProperty]
    private bool _mute;

    [ObservableProperty]
    private bool _echoEnabled = true;

    [ObservableProperty]
    private double _speechThresholdDbfs = -45;

    [ObservableProperty]
    private double _endSilenceMs = 500;

    public MainWindowViewModel(ConfigurationLoadResult configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _loadResult = configuration;
        _configuration = configuration.Configuration;

        InputSourceOptions = new[]
        {
            new ChoiceOption("system", "系统混音（WASAPI Loopback）"),
            new ChoiceOption("microphone", "麦克风（WASAPI Capture）"),
        };
        LanguageOptions = new[]
        {
            new ChoiceOption("zh", "中 → 英"),
            new ChoiceOption("en", "英 → 中"),
        };
        SubtitleModeOptions = new[]
        {
            new ChoiceOption("translation", "仅译文"),
            new ChoiceOption("bilingual", "双语（原文 + 译文）"),
            new ChoiceOption("off", "关闭"),
        };

        InputSourceOption = Find(InputSourceOptions, _configuration.Audio.Input.Source);
        LanguageOption = Find(LanguageOptions, _configuration.Ui.SourceLanguage.ToConfigurationValue());
        SubtitleModeOption = Find(SubtitleModeOptions, _configuration.Ui.Subtitles.ToConfigurationValue());
        Volume = _configuration.Audio.Output.Volume;
        Mute = _configuration.Audio.Output.Mute;
        EchoEnabled = _configuration.Audio.Echo.Enabled;
        SpeechThresholdDbfs = _configuration.Audio.Vad.SpeechThresholdDbfs;
        EndSilenceMs = _configuration.Audio.Vad.EndSilenceMs;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _pollTimer.Tick += (_, _) => Poll();

        StatusBarText = BuildStatusBar(null, running: false);
        _startupAlert = !HasAllApiKeys()
            // FR-602：未完成必要配置时，开始会话前就给出明确提示（不静默跑替身）。
            ? MissingKeysMessage()
            : configuration.Warnings.Count > 0
                ? "配置告警：" + string.Join("；", configuration.Warnings)
                : null;
        SetAlert(_startupAlert);
    }

    public IReadOnlyList<ChoiceOption> InputSourceOptions { get; }

    public IReadOnlyList<ChoiceOption> LanguageOptions { get; }

    public IReadOnlyList<ChoiceOption> SubtitleModeOptions { get; }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsRunning)
        {
            return;
        }

        if (!HasAllApiKeys())
        {
            SetAlert(MissingKeysMessage());
            return;
        }

        VoiceSession? session = null;
        try
        {
            var (recognizer, translator, synthesizers) = SessionFactory.CreateReal(_configuration);
            session = new VoiceSession(
                _configuration,
                recognizer,
                translator,
                synthesizers,
                _configuration.Ui.SourceLanguage);
            session.Start();

            _session = session;
            _renderedSegments.Clear();
            _subtitleHistory.Clear();
            SubtitleText = string.Empty;
            SetAlert(_startupAlert);
            IsRunning = true;
            CanStart = false;
            CanStop = true;
            StatusText = "运行中";
            _pollTimer.Start();
            Poll();
        }
        catch (Exception ex)
        {
            if (session is not null)
            {
                await session.StopAsync();
            }

            _session = null;
            IsRunning = false;
            CanStart = true;
            CanStop = false;
            StatusText = "空闲（启动失败）";
            SetAlert($"启动失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        CanStop = false;
        StatusText = "停止中…";

        var session = _session;
        if (session is not null)
        {
            await session.StopAsync();
            if (session.FinalSnapshot is { } snapshot)
            {
                UpdateSubtitles(snapshot);
                StatusBarText = BuildStatusBar(snapshot, running: false);
                UpdateHealth(snapshot, running: false);
            }
        }

        _pollTimer.Stop();
        _session = null;
        IsRunning = false;
        CanStart = true;
        CanStop = false;
        StatusText = "已停止";
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var audio = _configuration.Audio with
        {
            Input = _configuration.Audio.Input with { Source = InputSourceOption.Value },
            Vad = _configuration.Audio.Vad with
            {
                SpeechThresholdDbfs = SpeechThresholdDbfs,
                EndSilenceMs = (int)Math.Round(EndSilenceMs),
            },
            Output = _configuration.Audio.Output with { Volume = Volume, Mute = Mute },
            Echo = _configuration.Audio.Echo with { Enabled = EchoEnabled },
        };
        var ui = _configuration.Ui with
        {
            Subtitles = ResolveSubtitleMode(),
            SourceLanguage = ResolveLanguage(),
        };
        _configuration = _configuration with { Audio = audio, Ui = ui };

        try
        {
            UserSettingsStore.Save(_loadResult.UserConfigurationPath, _configuration);
            SettingsHint = $"已保存到 {_loadResult.UserConfigurationPath}，下次会话生效（FR-603）。";
            StatusBarText = BuildStatusBar(_session?.CaptureSnapshot(), IsRunning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SettingsHint = "设置未保存。";
            SetAlert($"保存设置失败：{ex.Message}");
        }
    }

    private void Poll()
    {
        var session = _session;
        var snapshot = session?.CaptureSnapshot();
        if (snapshot is null)
        {
            return;
        }

        UpdateSubtitles(snapshot);
        StatusBarText = BuildStatusBar(snapshot, IsRunning);
        UpdateHealth(snapshot, IsRunning);

        if (snapshot.Failure is not null)
        {
            StatusText = "会话异常（已取消）";
        }
    }

    private void UpdateSubtitles(VoiceSessionSnapshot snapshot)
    {
        var mode = ResolveSubtitleMode();
        var added = false;

        foreach (var segment in snapshot.SegmentSummaries)
        {
            if (_renderedSegments.Contains(segment.Id) || string.IsNullOrWhiteSpace(segment.TranslatedText))
            {
                continue;
            }

            var line = SubtitleFormatter.Format(segment, mode);
            if (line.Length == 0)
            {
                continue;
            }

            _subtitleHistory.Add(line);
            _renderedSegments.Add(segment.Id);
            added = true;
        }

        if (added)
        {
            SubtitleText = string.Join("\n\n", _subtitleHistory.Lines);
        }
    }

    private void UpdateHealth(VoiceSessionSnapshot snapshot, bool running)
    {
        var health = new SessionHealth
        {
            // 只给可读摘要，不回显密钥（NFR-08）。
            FailureMessage = snapshot.Failure is { } failure ? $"{failure.GetType().Name}: {failure.Message}" : null,
            Pauses = snapshot.Pauses,
            NoAudioInput = running && snapshot.Elapsed > TimeSpan.FromSeconds(3) && snapshot.CaptureCallbacks == 0,
        };

        SetAlert(SessionHealthText.Alert(health) ?? _startupAlert);
    }

    private string BuildStatusBar(VoiceSessionSnapshot? snapshot, bool running)
    {
        var providers = _configuration.Providers;
        var keys = "密钥来源："
            + $"ASR {providers.Asr.ApiKeySource.ToDisplayName()}｜"
            + $"MT {providers.Mt.ApiKeySource.ToDisplayName()}｜"
            + $"TTS {providers.Tts.ApiKeySource.ToDisplayName()}";

        if (snapshot is null)
        {
            return $"{keys}\n状态：空闲｜音源：{InputSourceOption}｜语言：{LanguageOption}｜字幕：{SubtitleModeOption}";
        }

        var latest = snapshot.SegmentSummaries.LastOrDefault(segment => segment.Latency is not null);
        var latency = latest?.Latency is { } value ? $"{value.TotalMilliseconds:F0}ms" : "无";
        var device = string.IsNullOrWhiteSpace(snapshot.CaptureDevice) ? "（启动中）" : snapshot.CaptureDevice;
        var state = snapshot.Failure is not null ? "异常" : running ? "运行中" : "已停止";
        var elapsed = running
            ? $"{snapshot.Elapsed.TotalSeconds:F0}s"
            : $"（时长 {snapshot.Elapsed.TotalSeconds:F0}s）";

        return keys
            + $"\n状态：{state} {elapsed}｜音源：{snapshot.InputSource}｜采集设备：{device}｜最近 SL：{latency}"
            + $"\n计数：提交 {snapshot.SubmittedSegments} / 在飞 {snapshot.PendingSegments} / 回声命中 {snapshot.EchoSuppressedCount}"
            + $" / 积压丢弃 {snapshot.BacklogDrops} / 阶段暂停丢弃 {snapshot.StagePausedDrops} / 通道未提交丢弃 {snapshot.UnsubmittedDropped}";
    }

    private bool HasAllApiKeys()
    {
        var providers = _configuration.Providers;
        return providers.Asr.HasApiKey && providers.Mt.HasApiKey && providers.Tts.HasApiKey;
    }

    private string MissingKeysMessage()
    {
        var providers = _configuration.Providers;
        var missing = new List<string>();
        if (!providers.Asr.HasApiKey)
        {
            missing.Add("ASR");
        }

        if (!providers.Mt.HasApiKey)
        {
            missing.Add("翻译");
        }

        if (!providers.Tts.HasApiKey)
        {
            missing.Add("合成");
        }

        return $"密钥未齐备（{string.Join("、", missing)}）：请把密钥写入用户配置或设置环境变量后重启程序；"
            + "可用 --verify-config 查看各密钥来源（FR-602）。";
    }

    private SubtitleMode ResolveSubtitleMode() =>
        SubtitleModeExtensions.TryParse(SubtitleModeOption.Value, out var mode)
            ? mode
            : SubtitleMode.TranslationOnly;

    private Language ResolveLanguage() =>
        LanguageConfigurationExtensions.TryParse(LanguageOption.Value, out var language) ? language : Language.Zh;

    private void SetAlert(string? text)
    {
        AlertText = text ?? string.Empty;
        HasAlert = !string.IsNullOrEmpty(AlertText);
    }

    private static ChoiceOption Find(IReadOnlyList<ChoiceOption> options, string value) =>
        options.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase))
        ?? options[0];

    /// <summary>下拉选项：Value 写配置，Display 给用户看（ComboBox 默认用 ToString 呈现）。</summary>
    public sealed record ChoiceOption(string Value, string Display)
    {
        public override string ToString() => Display;
    }
}
