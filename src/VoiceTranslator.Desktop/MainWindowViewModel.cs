using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;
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

    private AppConfiguration _configuration;
    private VoiceSession? _session;
    private DateTimeOffset _sessionStartedAt;
    private bool _sessionLogActive;
    private bool _sessionSpeak;
    private bool _initialized;

    /// <summary>当前生效的配置类告警（由 <see cref="ConfigurationValidator"/> 求值），界面与日志同源。</summary>
    private IReadOnlyList<ConfigurationWarning> _configWarnings = Array.Empty<ConfigurationWarning>();

    /// <summary>上次成功写入用户配置的日志开关值：用于判断本次保存是否改动了「需要重启才生效」的项。</summary>
    private bool _persistedDebug;

    /// <summary>本次会话启动时的配置快照（FR-702 的 <c>config</c> 记录按会话生效值写，不跟界面后来改动）。</summary>
    private AppConfiguration? _sessionConfiguration;

    /// <summary>最近一次写出的 JSONL 延迟取证文件路径（与 TSV 同前缀，导出时一起复制）。</summary>
    private string? _lastLatencyRecordPath;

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

    /// <summary>配置类告警（需重启/重新保存配置才消失）：与运行类告警分区显示，互不挤占。</summary>
    [ObservableProperty]
    private string _configWarningText = string.Empty;

    [ObservableProperty]
    private bool _hasConfigWarning;

    [ObservableProperty]
    private bool _hasMuteHint;

    [ObservableProperty]
    private string _muteHintText = "系统静音：采集到的是静音，翻译暂时没有输出（会话仍在运行）。请取消系统静音，或打开字幕/会话记录查看已有内容。";

    [ObservableProperty]
    private string _settingsHint = "音量立即生效；其余设置点「保存设置」后，下次开始会话生效。字幕模式切换对之后到达的字幕立即生效。主界面的「静音译文」只是本次运行的临时开关，不会被保存。";

    /// <summary>设置是否有未保存的更改（界面常驻提示，避免以为改完就生效）。</summary>
    [ObservableProperty]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    private ChoiceOption _inputSourceOption = new("system", "系统混音（WASAPI Loopback）");

    /// <summary>指定应用音源的目标进程（进程名或 pid，FR-106）；仅音源为 app 时生效。</summary>
    [ObservableProperty]
    private string _targetApp = string.Empty;

    /// <summary>当前有音频会话的进程名（下拉候选，可在下拉里手填其它进程）。</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _appOptions = Array.Empty<string>();

    /// <summary>Q-06：播报译文时对原声的处理方式（off / duck / mute），默认 off。</summary>
    [ObservableProperty]
    private ChoiceOption _duckingOption = new("off", "不处理（原声与译文叠加）");

    /// <summary>播报声道偏置（off / left / right）：译文只放一侧，原声保持不动。</summary>
    [ObservableProperty]
    private ChoiceOption _channelBiasOption = new("off", "不偏置（左右相同）");

    [ObservableProperty]
    private ChoiceOption _languageOption = new("en", "把外语翻成中文（英 → 中）");

    [ObservableProperty]
    private ChoiceOption _subtitleModeOption = new("translation", "仅译文");

    [ObservableProperty]
    private double _volume = 1.0;

    /// <summary>
    /// 译文静音：运行期临时开关（主界面按钮与 Ctrl+Alt+M 等效），不再作为设置项写入配置。
    /// 旧键 audio.output.mute 只在启动时读作初始状态（兼容迁移，见 docs/音频链路设计.md §8）。
    /// </summary>
    [ObservableProperty]
    private bool _mute;

    [ObservableProperty]
    private bool _echoEnabled = true;

    [ObservableProperty]
    private bool _speakOutput;

    /// <summary>停止后的本次会话小结（段数、停止时丢弃、开口段时长、记录路径）；运行中隐藏。</summary>
    [ObservableProperty]
    private string _sessionSummaryText = string.Empty;

    [ObservableProperty]
    private bool _hasSessionSummary;

    /// <summary>保存成功的顶栏确认文案（改设置即清除，避免一直挂着「已保存」）。</summary>
    [ObservableProperty]
    private string _saveConfirmationText = string.Empty;

    [ObservableProperty]
    private bool _hasSaveConfirmation;

    /// <summary>最近一次会话记录的文件名（路径太长，界面只显示文件名，完整路径用「打开文件夹」查看）。</summary>
    [ObservableProperty]
    private string _recordFileName = string.Empty;

    /// <summary>设置窗口「高级」里的日志开关（diagnostics.debug）：保存后下次启动生效。</summary>
    [ObservableProperty]
    private bool _debugLoggingEnabled;

    /// <summary>设置窗口「高级（一般不用改）」是否展开（用复选框控制，避免嵌套折叠面板点不开）。</summary>
    [ObservableProperty]
    private bool _showAdvancedSettings;

    /// <summary>设置窗口「运行日志」行下方的目录状态文案（FR-701）：随日志开关与目录是否存在变化。</summary>
    [ObservableProperty]
    private string _logFolderHint = string.Empty;

    /// <summary>「打开日志文件夹」按钮是否可用：未启用日志且目录不存在时置灰（FR-701 状态 4）。</summary>
    [ObservableProperty]
    private bool _canOpenLogFolder;

    /// <summary>打开日志文件夹失败的原因（设置窗口提示行红字，FR-701 状态 6）。</summary>
    [ObservableProperty]
    private string _logFolderErrorText = string.Empty;

    [ObservableProperty]
    private bool _hasLogFolderError;

    /// <summary>设置窗口里新填的识别密钥。初始为空：已保存的密钥不回显明文（NFR-08）。</summary>
    [ObservableProperty]
    private string _asrApiKeyInput = string.Empty;

    /// <summary>设置窗口里新填的翻译密钥；留空表示不改。</summary>
    [ObservableProperty]
    private string _mtApiKeyInput = string.Empty;

    /// <summary>设置窗口里新填的合成密钥；留空表示不改。</summary>
    [ObservableProperty]
    private string _ttsApiKeyInput = string.Empty;

    /// <summary>密钥状态（只含「配没配 / 来源 / 末几位」，不含完整密钥）。</summary>
    [ObservableProperty]
    private string _asrApiKeyStatus = string.Empty;

    [ObservableProperty]
    private string _mtApiKeyStatus = string.Empty;

    [ObservableProperty]
    private string _ttsApiKeyStatus = string.Empty;

    /// <summary>保存失败的提示（设置窗口内可见；同时也会写进告警区）。</summary>
    [ObservableProperty]
    private string _saveErrorText = string.Empty;

    [ObservableProperty]
    private bool _hasSaveError;

    /// <summary>字幕区空状态占位：没有字幕时告诉用户现在在等什么。</summary>
    [ObservableProperty]
    private string _subtitlePlaceholder = "还没有字幕：点「开始会话」开始监听。";

    [ObservableProperty]
    private bool _showSubtitlePlaceholder = true;

    /// <summary>字幕浮窗用的空状态文案（比主窗口更短）。</summary>
    [ObservableProperty]
    private string _floatingPlaceholder = "暂无字幕";

    /// <summary>字幕浮窗的「会话已停止」标记：停止后保留字幕内容，同时明确告知已不再监听。</summary>
    [ObservableProperty]
    private bool _floatingStoppedVisible;

    [ObservableProperty]
    private bool _sessionLogEnabled = true;

    [ObservableProperty]
    private bool _hasRecord;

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
            new ChoiceOption("app", "指定应用（进程环回）"),
        };

        DuckingOptions = new[]
        {
            new ChoiceOption("off", "不处理（原声与译文叠加）"),
            new ChoiceOption("duck", "压低原声（-12dB，不影响译文）"),
            new ChoiceOption("mute", "静音原声（不影响译文）"),
        };

        ChannelBiasOptions = new[]
        {
            new ChoiceOption("off", "不偏置（左右相同）"),
            new ChoiceOption("left", "译文仅左声道"),
            new ChoiceOption("right", "译文仅右声道"),
        };
        LanguageOptions = new[]
        {
            new ChoiceOption("en", "把外语翻成中文（英 → 中）"),
            new ChoiceOption("zh", "把中文翻成外语（中 → 英）"),
        };
        SubtitleModeOptions = new[]
        {
            new ChoiceOption("translation", "仅译文"),
            new ChoiceOption("bilingual", "双语（原文 + 译文）"),
            new ChoiceOption("off", "关闭"),
        };

        InputSourceOption = Find(InputSourceOptions, _configuration.Audio.Input.Source);
        TargetApp = _configuration.Audio.Input.App;
        RefreshAppOptions();
        ApplyInputsFromConfiguration();
        _persistedDebug = _configuration.Diagnostics.Debug;
        RefreshApiKeyStatus();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _pollTimer.Tick += (_, _) => Poll();

        StatusBarText = BuildStatusBar(null, running: false);
        // 启动：直接用加载时的结构化告警（此时配置已按文件求值），之后再按「保存/会话启动」重新求值。
        _configWarnings = configuration.Warnings;
        PublishConfigurationWarnings();

        _initialized = true;
        RefreshSubtitlePlaceholder();
        RefreshLogFolderState();
    }

    public IReadOnlyList<ChoiceOption> InputSourceOptions { get; }

    /// <summary>Q-06 原声处理选项（off / duck / mute）。</summary>
    public IReadOnlyList<ChoiceOption> DuckingOptions { get; }

    /// <summary>播报声道偏置选项（off / left / right）。</summary>
    public IReadOnlyList<ChoiceOption> ChannelBiasOptions { get; }

    public IReadOnlyList<ChoiceOption> LanguageOptions { get; }

    public IReadOnlyList<ChoiceOption> SubtitleModeOptions { get; }

    /// <summary>最近一次自动保存的会话记录路径；为空时导出按钮禁用。</summary>
    public string? LastRecordPath { get; private set; }

    /// <summary>
    /// 保存/恢复默认后发现「只有重启程序才生效」的改动（日志开关）时触发。
    /// 视图模型不持有窗口，由设置窗口订阅后弹确认框并决定是否立即重启。
    /// </summary>
    public event Action? RestartRequired;

    /// <summary>重启前先停掉正在运行的会话（停止收尾与正常停止一致）。</summary>
    public Task StopBeforeRestartAsync() => IsRunning ? StopAsync() : Task.CompletedTask;

    /// <summary>重启进程失败时把原因显示在设置窗口与告警区（不抛异常，避免连带退出）。</summary>
    public void ReportRestartFailure(string message)
    {
        SaveErrorText = $"自动重启失败，请手动关闭后重新打开：{message}";
        HasSaveError = true;
        SetAlert($"自动重启失败：{message}");
    }

    /// <summary>热键/托盘用：按当前状态开始或停止会话。</summary>
    public Task ToggleSessionAsync() => IsRunning ? StopAsync() : StartAsync();

    /// <summary>热键/托盘/主界面按钮共用：切换静音，运行中立即作用于播放器（FR-403、FR-503）。</summary>
    [RelayCommand]
    public void ToggleMute()
    {
        // 播报关闭时既不合成都不是播，静音没有意义：按钮置灰，热键同样不生效，两个入口语义一致。
        if (!CanToggleMute)
        {
            return;
        }

        Mute = !Mute;
    }

    /// <summary>当前实际是否在播报译文：运行中看会话启动时的取值，空闲看待保存的设置。</summary>
    public bool OutputSpeaking => IsRunning ? _sessionSpeak : SpeakOutput;

    /// <summary>静音按钮是否可用（只在播报开启时才有意义）。</summary>
    public bool CanToggleMute => OutputSpeaking;

    /// <summary>静音按钮文案：播报关闭时直接写明原因，避免以为点了没反应。</summary>
    public string MuteButtonText => !OutputSpeaking
        ? "静音（未开启播报）"
        : Mute ? "取消静音" : "静音译文";

    partial void OnVolumeChanged(double value)
    {
        _session?.SetOutputVolume(value);
        MarkSettingsChanged();
    }

    partial void OnMuteChanged(bool value)
    {
        _session?.SetOutputMute(value);
        OnPropertyChanged(nameof(MuteButtonText));
        if (!IsRunning)
        {
            // 空闲时也要刷新状态栏里的「（静音）」标记；运行中由轮询刷新。
            StatusBarText = BuildStatusBar(_session?.CaptureSnapshot(), running: false);
        }
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(OutputSpeaking));
        OnPropertyChanged(nameof(CanToggleMute));
        OnPropertyChanged(nameof(MuteButtonText));
    }

    partial void OnInputSourceOptionChanged(ChoiceOption value) => MarkSettingsChanged();

    partial void OnTargetAppChanged(string value) => MarkSettingsChanged();

    partial void OnLanguageOptionChanged(ChoiceOption value) => MarkSettingsChanged();

    partial void OnSubtitleModeOptionChanged(ChoiceOption value) => MarkSettingsChanged();

    partial void OnEchoEnabledChanged(bool value) => MarkSettingsChanged();

    partial void OnSpeakOutputChanged(bool value)
    {
        MarkSettingsChanged();
        OnPropertyChanged(nameof(OutputSpeaking));
        OnPropertyChanged(nameof(CanToggleMute));
        OnPropertyChanged(nameof(MuteButtonText));
        if (!IsRunning)
        {
            // 空闲时「播报/只出字幕」变了，状态栏的音量与静音段也要跟着出现或消失。
            StatusBarText = BuildStatusBar(_session?.CaptureSnapshot(), running: false);
        }
    }

    partial void OnDuckingOptionChanged(ChoiceOption value) => MarkSettingsChanged();

    partial void OnChannelBiasOptionChanged(ChoiceOption value) => MarkSettingsChanged();

    partial void OnSessionLogEnabledChanged(bool value) => MarkSettingsChanged();

    partial void OnSpeechThresholdDbfsChanged(double value) => MarkSettingsChanged();

    partial void OnEndSilenceMsChanged(double value) => MarkSettingsChanged();

    partial void OnAsrApiKeyInputChanged(string value) => MarkSettingsChanged();

    partial void OnMtApiKeyInputChanged(string value) => MarkSettingsChanged();

    partial void OnTtsApiKeyInputChanged(string value) => MarkSettingsChanged();

    partial void OnDebugLoggingEnabledChanged(bool value)
    {
        MarkSettingsChanged();
        RefreshLogFolderState();
    }

    partial void OnShowAdvancedSettingsChanged(bool value)
    {
        if (value)
        {
            RefreshLogFolderState();
        }
    }

    /// <summary>设置改动即提示「未保存」：保存按钮常驻可点，避免以为改完就生效。</summary>
    private void MarkSettingsChanged()
    {
        if (!_initialized)
        {
            return;
        }

        HasUnsavedChanges = true;
        HasSaveConfirmation = false;
        SaveConfirmationText = string.Empty;
        HasSaveError = false;
        SaveErrorText = string.Empty;
        SettingsHint = "有未保存的更改：点「保存设置」后生效（音量已即时生效；静音按钮是本次运行的临时开关）。";
    }

    /// <summary>密钥状态文案：只显示来源与末几位，绝不回显完整密钥（NFR-08）。</summary>
    private void RefreshApiKeyStatus()
    {
        var providers = _configuration.Providers;
        AsrApiKeyStatus = ApiKeyStatusText.Describe(providers.Asr.ApiKey, providers.Asr.ApiKeySource, ConfigurationLoader.AsrApiKeyVariable);
        MtApiKeyStatus = ApiKeyStatusText.Describe(providers.Mt.ApiKey, providers.Mt.ApiKeySource, ConfigurationLoader.MtApiKeyVariable);
        TtsApiKeyStatus = ApiKeyStatusText.Describe(providers.Tts.ApiKey, providers.Tts.ApiKeySource, ConfigurationLoader.TtsApiKeyVariable);
    }

    /// <summary>把用户新填的密钥并入内存配置（下次开始会话即生效），来源记为「用户配置」。</summary>
    private static AppConfiguration ApplyApiKeys(AppConfiguration configuration, ProviderApiKeys keys)
    {
        var providers = configuration.Providers;

        return configuration with
        {
            Providers = providers with
            {
                Asr = keys.Asr is { } asr
                    ? providers.Asr with { ApiKey = asr, ApiKeySource = ApiKeySource.UserFile }
                    : providers.Asr,
                Mt = keys.Mt is { } mt
                    ? providers.Mt with { ApiKey = mt, ApiKeySource = ApiKeySource.UserFile }
                    : providers.Mt,
                Tts = keys.Tts is { } tts
                    ? providers.Tts with { ApiKey = tts, ApiKeySource = ApiKeySource.UserFile }
                    : providers.Tts,
            },
        };
    }

    /// <summary>字幕区空状态：运行时说明「正在监听」，空闲时说明如何开始。</summary>
    private void RefreshSubtitlePlaceholder()
    {
        var empty = string.IsNullOrWhiteSpace(SubtitleText);
        ShowSubtitlePlaceholder = empty;
        SubtitlePlaceholder = IsRunning
            ? "正在监听：听到一句话后，这里会出现译文。"
            : "还没有字幕：点「开始会话」开始监听。";
        FloatingPlaceholder = IsRunning ? "正在监听…" : "暂无字幕";
        FloatingStoppedVisible = !IsRunning && !empty;
    }

    /// <summary>
    /// 启动会话用的配置：音量与静音是运行期状态（静音已不是设置项），
    /// 开始会话时随界面当前值带入，避免「调了音量 / 按了静音，一重新开始就丢」。
    /// </summary>
    private AppConfiguration BuildSessionConfiguration() => _configuration with
    {
        Audio = _configuration.Audio with
        {
            Output = _configuration.Audio.Output with { Volume = Volume, Mute = Mute },
        },
    };

    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning)
        {
            return;
        }

        // 会话启动之前重新对当前配置求值：上一轮保存后到现在的改动都要反映在界面告警上。
        RefreshConfigurationWarnings("会话启动");

        if (!HasAllApiKeys())
        {
            SetAlert(MissingKeysMessage());
            return;
        }

        VoiceSession? session = null;
        try
        {
            // 音量与静音属于运行期状态（静音已不是设置项）：开始会话时把界面上的当前值带进会话配置。
            var sessionConfiguration = BuildSessionConfiguration();
            var (recognizer, translator, synthesizers) = SessionFactory.CreateReal(sessionConfiguration);
            session = new VoiceSession(
                sessionConfiguration,
                recognizer,
                translator,
                synthesizers,
                sessionConfiguration.Ui.SourceLanguage);
            session.Start();

            _session = session;
            _subtitleHistory.Clear();
            SubtitleText = string.Empty;
            _sessionStartedAt = DateTimeOffset.Now;
            _sessionLogActive = sessionConfiguration.Ui.SessionLog;
            _sessionSpeak = sessionConfiguration.Audio.Output.Speak;
            _sessionConfiguration = sessionConfiguration;
            _lastLatencyRecordPath = null;
            HasMuteHint = false;
            HasSessionSummary = false;
            SessionSummaryText = string.Empty;
            SetAlert(null);
            IsRunning = true;
            CanStart = false;
            CanStop = true;
            StatusText = "正在监听…";
            RefreshSubtitlePlaceholder();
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
    public async Task StopAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        CanStop = false;
        StatusText = "停止中…（最多再等 1.5 秒把最后一句收尾）";

        var session = _session;
        if (session is not null)
        {
            await session.StopAsync();
            if (session.FinalSnapshot is { } snapshot)
            {
                UpdateSubtitles(snapshot);
                StatusBarText = BuildStatusBar(snapshot, running: false);
                UpdateHealth(snapshot, running: false);
                var recordPath = TryWriteSessionRecord(snapshot);
                SessionSummaryText = BuildSessionSummary(snapshot, recordPath);
                HasSessionSummary = true;
            }
        }

        _pollTimer.Stop();
        _session = null;
        IsRunning = false;
        CanStart = true;
        CanStop = false;
        HasMuteHint = false;
        StatusText = "已停止";
        RefreshSubtitlePlaceholder();
    }

    /// <summary>停止后的本次会话小结（Q-14）：段数、停止时丢段、最后一句是否补成段、记录文件名。</summary>
    private static string BuildSessionSummary(VoiceSessionSnapshot snapshot, string? recordPath)
    {
        var total = snapshot.SegmentSummaries.Count;
        var translated = snapshot.SegmentSummaries.Count(segment => !string.IsNullOrWhiteSpace(segment.TranslatedText));
        var parts = new List<string> { $"本次会话 {total} 段，{translated} 段出了译文" };

        if (snapshot.StoppedDrops > 0)
        {
            parts.Add($"停止时还有 {snapshot.StoppedDrops} 段没跑完，已丢弃");
        }

        if (snapshot.StopOpenSegment > TimeSpan.Zero)
        {
            var seconds = snapshot.StopOpenSegment.TotalSeconds.ToString("F1");
            parts.Add(snapshot.StopOpenSegmentFlushed
                ? $"停止时刚说了一半的最后一句（{seconds}s）已补成段"
                : $"停止时刚说了一半的最后一句只有 {seconds}s，未达到成段时长");
        }

        return string.Join("；", parts) + "。\n"
            + (recordPath is not null
                ? $"会话记录已保存：{Path.GetFileName(recordPath)}（点「打开记录文件夹」查看）"
                : total == 0
                    ? "本次没有识别到字幕，未生成会话记录。"
                    : "本次没有保存会话记录（可在设置里打开「停止时保存会话记录」）。");
    }

    /// <summary>打开最近一次会话记录所在文件夹并选中该文件（路径太长，界面只显示文件名）。</summary>
    [RelayCommand]
    private void OpenRecordFolder()
    {
        if (LastRecordPath is { } path)
        {
            RevealInExplorer(path);
        }
    }

    /// <summary>打开用户配置文件所在文件夹（保存提示里不再直接显示长路径）。</summary>
    [RelayCommand]
    private void OpenConfigFolder()
    {
        var directory = Path.GetDirectoryName(_loadResult.UserConfigurationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            RevealInExplorer(directory);
        }
    }

    /// <summary>
    /// FR-701：打开运行日志所在目录。启用日志时路径只有 <see cref="RuntimeLog.LogDirectory"/> 一个来源；
    /// 未启用时只查「已存在的目录」（<see cref="LogDirectoryResolver.FindExistingDirectory"/> 不建目录、不探测写）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenLogFolder))]
    private void OpenLogFolder()
    {
        HasLogFolderError = false;
        LogFolderErrorText = string.Empty;

        var directory = ResolveLogDirectory();
        if (directory is null || !Directory.Exists(directory))
        {
            // 状态 2：已启用但目录在运行中被删——只提示，不启动进程、不重建目录。
            LogFolderErrorText = directory is null
                ? "日志文件夹不存在：打开上面的运行日志开关并重启后，日志会写在这里"
                : $"日志文件夹已被删除或无法访问：{directory}";
            HasLogFolderError = true;
            SetAlert(LogFolderErrorText);
            RefreshLogFolderState();
            return;
        }

        if (TryRevealInExplorer(directory) is { } error)
        {
            LogFolderErrorText = $"打开日志文件夹失败：{error}";
            HasLogFolderError = true;
            SetAlert(LogFolderErrorText);
        }
    }

    /// <summary>
    /// 按「本次进程是否启用日志」与「目录是否存在」刷新按钮可用性与提示文案（FR-701 六态行为表）。
    /// 未启用日志时只做 <see cref="Directory.Exists"/> 判定，不建目录、不写探测文件。
    /// </summary>
    public void RefreshLogFolderState()
    {
        var activeDirectory = RuntimeLog.LogDirectory;
        var directory = activeDirectory
                        ?? LogDirectoryResolver.FindExistingDirectory(
                            AppContext.BaseDirectory,
                            LogDirectoryResolver.DefaultFallbackDirectory);
        var exists = directory is not null && Directory.Exists(directory);

        CanOpenLogFolder = activeDirectory is not null || exists;
        LogFolderHint = activeDirectory switch
        {
            not null when exists => "日志在软件目录的 logs 文件夹，最多占 10MB；日志里不会出现密钥",
            not null => $"日志文件夹已被删除或无法访问：{directory}",
            // 开关已改为开但本次进程还没启用日志（刚保存未重启）：先说清「重启后生效」。
            null when DebugLoggingEnabled => "已打开日志开关，重启程序后生效",
            null when exists => "当前没有记录日志（上面的开关关着）；里面是上一次留下的记录",
            _ => "打开上面的运行日志开关并重启后，日志会写在这里",
        };
    }

    /// <summary>启用日志时只认进程实际使用的目录；未启用时只找已存在的目录（不推导、不创建）。</summary>
    private static string? ResolveLogDirectory() =>
        RuntimeLog.LogDirectory
        ?? LogDirectoryResolver.FindExistingDirectory(
            AppContext.BaseDirectory,
            LogDirectoryResolver.DefaultFallbackDirectory);

    private void RevealInExplorer(string path)
    {
        if (TryRevealInExplorer(path) is { } error)
        {
            SetAlert($"打开文件夹失败：{error}");
        }
    }

    /// <summary>打开资源管理器并选中路径；返回失败原因（成功为 null），不抛异常。</summary>
    private static string? TryRevealInExplorer(string path)
    {
        try
        {
            var arguments = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", arguments)
            {
                UseShellExecute = true,
            });
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return ex.Message;
        }
    }

    /// <summary>枚举当前有音频会话的进程名，供「指定应用」下拉选择（FR-106）。</summary>
    public void RefreshAppOptions()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var index = 0; index < sessions.Count; index++)
            {
                try
                {
                    var processId = (int)sessions[index].GetProcessID;
                    if (processId <= 0)
                    {
                        continue;
                    }

                    using var process = System.Diagnostics.Process.GetProcessById(processId);
                    if (!string.IsNullOrWhiteSpace(process.ProcessName))
                    {
                        names.Add(process.ProcessName);
                    }
                }
                catch (Exception)
                {
                    // 会话对应的进程可能已退出，跳过即可。
                }
            }

            AppOptions = names.ToArray();
        }
        catch (Exception)
        {
            // 没有渲染设备或会话枚举失败时保持空候选，不影响其它设置。
            AppOptions = Array.Empty<string>();
        }
    }

    [RelayCommand]
    private void RefreshApps() => RefreshAppOptions();

    [RelayCommand]
    private void SaveSettings()
    {
        var apiKeys = ProviderApiKeys.FromInputs(AsrApiKeyInput, MtApiKeyInput, TtsApiKeyInput);
        var debugChanged = DebugLoggingEnabled != _persistedDebug;

        var audio = _configuration.Audio with
        {
            Input = _configuration.Audio.Input with { Source = InputSourceOption.Value, App = TargetApp.Trim() },
            Vad = _configuration.Audio.Vad with
            {
                SpeechThresholdDbfs = SpeechThresholdDbfs,
                EndSilenceMs = (int)Math.Round(EndSilenceMs),
            },
            // 静音是运行期开关，不写回配置：这里保留 audio.output.mute 的旧值（兼容迁移），
            // 界面上的静音/取消静音只在本次运行内生效。
            Output = _configuration.Audio.Output with { Volume = Volume, Speak = SpeakOutput, Ducking = DuckingOption.Value, ChannelBias = ChannelBiasOption.Value },
            Echo = _configuration.Audio.Echo with { Enabled = EchoEnabled },
        };
        var ui = _configuration.Ui with
        {
            Subtitles = ResolveSubtitleMode(),
            SourceLanguage = ResolveLanguage(),
            SessionLog = SessionLogEnabled,
        };
        _configuration = _configuration with
        {
            Audio = audio,
            Ui = ui,
            // 日志开关只在启动时读取，保存后下次启动生效（命令行 --debug / 环境变量 VT_DEBUG 仍可覆盖）。
            Diagnostics = _configuration.Diagnostics with { Debug = DebugLoggingEnabled },
        };
        HasSaveError = false;
        SaveErrorText = string.Empty;

        try
        {
            // 密钥只写用户配置（合并且保留其它键）；没填的供应商不动原有值。
            UserSettingsStore.Save(_loadResult.UserConfigurationPath, _configuration, apiKeys);

            if (apiKeys.HasAny)
            {
                _configuration = ApplyApiKeys(_configuration, apiKeys);

                // 清空输入框：保存后不再保留明文，也不用回显已保存的密钥（NFR-08）。
                AsrApiKeyInput = string.Empty;
                MtApiKeyInput = string.Empty;
                TtsApiKeyInput = string.Empty;
                RefreshApiKeyStatus();
                RefreshConfigurationWarnings("保存设置（填入密钥）");
            }

            HasUnsavedChanges = false;
            SaveConfirmationText = debugChanged
                ? "已保存，下次开始会话生效；日志开关已保存，重启程序后生效。"
                : "已保存，下次开始会话生效";
            HasSaveConfirmation = true;
            SettingsHint = apiKeys.HasAny
                ? "已保存，下次开始会话生效；密钥只写进用户配置，界面不回显。"
                : "已保存，下次开始会话生效。";
            if (debugChanged)
            {
                SettingsHint += "日志开关下次启动程序生效。";
            }

            StatusBarText = BuildStatusBar(_session?.CaptureSnapshot(), IsRunning);

            // 保存后立即对「刚保存的配置」重新求值：该消失的告警消失、该出现的出现，并写日志（出现/解除/条数）。
            RefreshConfigurationWarnings("保存设置");

            // 日志开关只有重启才生效：保存完成后询问是否现在重启（由设置窗口弹确认框）。
            if (debugChanged)
            {
                _persistedDebug = DebugLoggingEnabled;
                RestartRequired?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SettingsHint = "设置未保存。";
            SaveErrorText = $"保存失败，设置没有写入：{ex.Message}";
            HasSaveError = true;
            SetAlert($"保存设置失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 恢复默认设置（界面已二次确认）：把界面设置项与用户配置里的对应项都写回内置默认值。
    /// 三处已保存的密钥（值、来源与是否存在）以及文件里界面没暴露的键一律不动（NFR-08）。
    /// </summary>
    public void ResetSettingsToDefaults()
    {
        var debugBefore = _configuration.Diagnostics.Debug;
        try
        {
            UserSettingsStore.ResetToDefaults(_loadResult.UserConfigurationPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportStoreFailure("恢复默认设置", ex);
            return;
        }

        ReloadConfigurationFromDisk();
        ApplyInputsFromConfiguration();
        ClearApiKeyInputs();
        _persistedDebug = _configuration.Diagnostics.Debug;
        AfterSettingsStoreChanged("恢复默认设置", "已恢复默认设置；已保存的 API 密钥没有改动。",
            "已恢复默认设置：界面与配置都回到默认值，已保存的 API 密钥保持不变。");

        if (debugBefore != _configuration.Diagnostics.Debug)
        {
            RestartRequired?.Invoke();
        }
    }

    /// <summary>
    /// 删除已保存的 API 密钥（界面已二次确认）：只移除用户配置里 <c>providers.asr/mt/tts.apiKey</c> 三个值，
    /// 其它配置原样保留。环境变量提供的密钥不在该文件里，删除后仍可继续使用。
    /// </summary>
    public void DeleteSavedApiKeys()
    {
        try
        {
            UserSettingsStore.RemoveApiKeys(_loadResult.UserConfigurationPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportStoreFailure("删除已保存的密钥", ex);
            return;
        }

        // 重新按「用户配置 > 环境变量 > 仓库配置 > 内置默认」加载：状态行如实反映剩余来源（例如环境变量）。
        ReloadConfigurationFromDisk();
        ClearApiKeyInputs();
        AfterSettingsStoreChanged("删除已保存的密钥", "已删除用户配置里保存的三处 API 密钥。",
            "已删除用户配置里的三处密钥（环境变量提供的密钥不受影响）；要正常使用需重新填入并保存。");
    }

    /// <summary>重新读盘加载配置：让界面上的密钥来源、缺密钥拦截与文件内容保持一致。</summary>
    private void ReloadConfigurationFromDisk()
    {
        var reloaded = ConfigurationLoader.Load(new ConfigurationLoadOptions
        {
            BaseConfigurationPath = _loadResult.BaseConfigurationPath,
            UserConfigurationPath = _loadResult.UserConfigurationPath,
        });
        _configuration = reloaded.Configuration;
    }

    /// <summary>把当前配置回填到界面绑定项（构造与恢复默认共用）。</summary>
    private void ApplyInputsFromConfiguration()
    {
        InputSourceOption = Find(InputSourceOptions, _configuration.Audio.Input.Source);
        TargetApp = _configuration.Audio.Input.App;
        LanguageOption = Find(LanguageOptions, _configuration.Ui.SourceLanguage.ToConfigurationValue());
        SubtitleModeOption = Find(SubtitleModeOptions, _configuration.Ui.Subtitles.ToConfigurationValue());
        Volume = _configuration.Audio.Output.Volume;
        Mute = _configuration.Audio.Output.Mute;
        EchoEnabled = _configuration.Audio.Echo.Enabled;
        SpeakOutput = _configuration.Audio.Output.Speak;
        DuckingOption = Find(DuckingOptions, _configuration.Audio.Output.Ducking);
        ChannelBiasOption = Find(ChannelBiasOptions, _configuration.Audio.Output.ChannelBias);
        SessionLogEnabled = _configuration.Ui.SessionLog;
        SpeechThresholdDbfs = _configuration.Audio.Vad.SpeechThresholdDbfs;
        EndSilenceMs = _configuration.Audio.Vad.EndSilenceMs;
        DebugLoggingEnabled = _configuration.Diagnostics.Debug;
    }

    /// <summary>清空密钥输入框：保存/删除后不保留明文，也不回显已保存的密钥（NFR-08）。</summary>
    private void ClearApiKeyInputs()
    {
        AsrApiKeyInput = string.Empty;
        MtApiKeyInput = string.Empty;
        TtsApiKeyInput = string.Empty;
    }

    /// <summary>写配置成功后的统一收尾：清未保存提示、刷新密钥状态与配置告警、更新顶栏确认文案。</summary>
    private void AfterSettingsStoreChanged(string trigger, string confirmation, string hint)
    {
        RefreshApiKeyStatus();
        RefreshConfigurationWarnings(trigger);
        HasUnsavedChanges = false;
        HasSaveError = false;
        SaveErrorText = string.Empty;
        SaveConfirmationText = confirmation;
        HasSaveConfirmation = true;
        SettingsHint = hint;
        StatusBarText = BuildStatusBar(_session?.CaptureSnapshot(), IsRunning);
    }

    private void ReportStoreFailure(string action, Exception exception)
    {
        SaveErrorText = $"{action}失败，配置没有写入：{exception.Message}";
        HasSaveError = true;
        SetAlert($"{action}失败：{exception.Message}");
    }

    /// <summary>密钥补齐后清掉「还缺密钥」的启动告警（运行中不覆盖会话告警）。</summary>
    private void RefreshConfigurationWarnings(
        string trigger,
        IReadOnlyList<ConfigurationWarning>? evaluated = null,
        bool logDiff = true)
    {
        if (evaluated is { } supplied)
        {
            _configWarnings = supplied;
            PublishConfigurationWarnings();
            return;
        }

        // 对「当前配置」重新求值；文件级问题（基础配置缺失/损坏）只能靠重启消除，沿用加载时的结论。
        var fileWarnings = _loadResult.Warnings
            .Where(warning => warning.Id.StartsWith("config.", StringComparison.Ordinal));
        var merged = ConfigurationValidator.Validate(_configuration)
            .Concat(fileWarnings)
            .GroupBy(warning => warning.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();

        if (logDiff)
        {
            foreach (var added in merged.Where(warning => _configWarnings.All(old => old.Id != warning.Id)))
            {
                RuntimeLog.Warn(LogArea.Configuration, $"配置告警出现 [{added.Id}]：{added.DisplayText}");
            }

            foreach (var removed in _configWarnings.Where(old => merged.All(warning => warning.Id != old.Id)))
            {
                RuntimeLog.Info(LogArea.Configuration, $"配置告警解除 [{removed.Id}]：{removed.DisplayText}");
            }

            RuntimeLog.Info(LogArea.Configuration, $"配置告警重新评估（{trigger}）：{merged.Count} 条");
        }

        _configWarnings = merged;
        PublishConfigurationWarnings();
    }

    /// <summary>把配置类告警发布到界面（密钥缺失用一句人话提示，其余逐条列出；需重启的带标注）。</summary>
    private void PublishConfigurationWarnings()
    {
        var lines = new List<string>();
        if (!HasAllApiKeys())
        {
            // FR-602：未完成必要配置时，开始会话前就给出明确提示（不静默跑替身）。
            lines.Add(MissingKeysMessage());
        }

        var warnings = _configWarnings
            .Where(warning => !warning.Id.EndsWith(".apiKey", StringComparison.Ordinal))
            .Select(warning => warning.DisplayText)
            .ToList();
        if (warnings.Count > 0)
        {
            // 配置类与运行类分区显示：统一加「配置告警」前缀，和红色运行告警区分开。
            lines.Add("配置告警：" + string.Join("；", warnings));
        }

        ConfigWarningText = string.Join("\n", lines);
        HasConfigWarning = lines.Count > 0;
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
        // 静音时环回仍有回调但不切段（--verify-mute 实测），字幕关闭时用户会完全无感知：
        // 固定显示一条状态提示，避免把「系统静音」误判为程序失灵（FR-105）。
        HasMuteHint = IsRunning
            && snapshot.SystemMuted == true
            && ResolveSubtitleMode() == SubtitleMode.Off;

        if (snapshot.Failure is not null)
        {
            StatusText = "会话异常（已取消）";
        }
    }

    private void UpdateSubtitles(VoiceSessionSnapshot snapshot)
    {
        // 按段序装配（SubtitleHistory 内部等齐）：并发翻译完成先后不得颠倒历史行。
        if (_subtitleHistory.Append(snapshot.SegmentSummaries, ResolveSubtitleMode()))
        {
            SubtitleText = string.Join("\n\n", _subtitleHistory.Lines);
        }

        RefreshSubtitlePlaceholder();
    }

    /// <summary>状态栏里的声道偏置提示（off 时不显示；建议戴耳机便于分辨左右）。</summary>
    private string ChannelBiasText => ChannelBiasRules.Parse(ChannelBiasOption.Value) switch
    {
        OutputChannelBias.Left => "｜声道：译文仅左（建议戴耳机）",
        OutputChannelBias.Right => "｜声道：译文仅右（建议戴耳机）",
        _ => string.Empty,
    };

    private void UpdateHealth(VoiceSessionSnapshot snapshot, bool running)
    {
        var health = new SessionHealth
        {
            // 只给可读摘要，不回显密钥（NFR-08）。
            FailureMessage = snapshot.Failure is { } failure ? ProviderErrorText.Describe(failure) : null,
            Pauses = snapshot.Pauses,
            // 告警提前（2026-12-18）：没有回调 2 秒就提示；有回调但连续 3 秒无有效信号也提示，
            // 系统静音/音源没出声时尽早告诉用户，别让他干等（FR-105）。
            NoAudioInput = running && snapshot.Elapsed > TimeSpan.FromSeconds(2) && snapshot.CaptureCallbacks == 0,
            SilentInputFor = running && snapshot.CaptureCallbacks > 0 && snapshot.SilentFor > TimeSpan.FromSeconds(3)
                ? snapshot.SilentFor
                : null,
        };

        SetAlert(SessionHealthText.Alert(health) ?? snapshot.CaptureRecoveryHint);
    }

    private string BuildStatusBar(VoiceSessionSnapshot? snapshot, bool running)
    {
        var providers = _configuration.Providers;
        var keys = "密钥来源："
            + $"识别 {providers.Asr.ApiKeySource.ToDisplayName()}｜翻译 {providers.Mt.ApiKeySource.ToDisplayName()}｜"
            + $"合成 {providers.Tts.ApiKeySource.ToDisplayName()}";
        var speaking = running ? _sessionSpeak : SpeakOutput;
        var speak = speaking ? "播报译文" : "只出字幕（不播报）";
        // 播报关闭时没有合成与播放，音量/静音/声道偏置都不适用：状态栏不再显示，避免误导。
        var output = speaking
            ? $"｜音量 {Volume * 100:F0}%{(Mute ? "（静音）" : string.Empty)}{ChannelBiasText}"
            : string.Empty;

        if (snapshot is null)
        {
            return $"{keys}\n状态：空闲｜{LanguageOption}｜音源：{InputSourceOption}｜{speak}｜字幕：{SubtitleModeOption}"
                + output;
        }

        var latest = snapshot.SegmentSummaries.LastOrDefault(
            segment => segment.Latency is not null || segment.TranslationLatency is not null);
        // 不播报模式没有播放打点（SL 恒为 null），改用「段结束 → 译文产出」作为最近延迟，避免一直显示「无」。
        var latency = latest switch
        {
            { Latency: { } sl } => $"{sl.TotalMilliseconds:F0}ms（到首帧播出）",
            { TranslationLatency: { } translated } => $"{translated.TotalMilliseconds:F0}ms（到译文产出）",
            _ => "—",
        };
        var device = string.IsNullOrWhiteSpace(snapshot.CaptureDevice) ? "（启动中）" : snapshot.CaptureDevice;
        var state = snapshot.Failure is not null ? "异常" : running ? "正在监听" : "已停止";
        var elapsed = running
            ? $"{snapshot.Elapsed.TotalSeconds:F0}s"
            : $"（时长 {snapshot.Elapsed.TotalSeconds:F0}s）";
        var lastFailure = snapshot.SegmentSummaries.LastOrDefault(
            segment => segment.DropReason is SegmentDropReason.RecognitionFailed
                or SegmentDropReason.TranslationFailed
                or SegmentDropReason.SynthesisFailed);
        var failureLine = lastFailure is null
            ? string.Empty
            : $"\n最近失败：{Truncate(ProviderErrorText.DescribeDetail(lastFailure.DropDetail) ?? "未知失败", 80)}";

        // 停止收尾（Q-14）：只在停止后的快照里出现，把「最后一句是否补上、丢了几段」直接摆在界面。
        var stopTail = snapshot.StopOpenSegment > TimeSpan.Zero || snapshot.StoppedDrops > 0
            ? $"｜停止收尾：最后一句 {snapshot.StopOpenSegment.TotalSeconds:F1}s"
              + $"（{(snapshot.StopOpenSegmentFlushed ? "已补译" : "未成段")}）、丢弃 {snapshot.StoppedDrops} 段"
            : string.Empty;

        return keys
            + $"\n状态：{state} {elapsed}｜{speak}｜音源：{snapshot.InputSource}｜采集设备：{device}"
            + $"{output}｜最近延迟：{latency}{stopTail}"
            + $"\n计数：已提交 {snapshot.SubmittedSegments} 段｜处理中 {snapshot.PendingSegments}｜回声过滤 {snapshot.EchoSuppressedCount}"
            + $"｜积压丢弃 {snapshot.BacklogDrops}｜阶段暂停丢弃 {snapshot.StagePausedDrops}｜停止丢弃 {snapshot.StoppedDrops}"
            + (snapshot.CaptureRecoveries > 0 ? $"｜设备重建 {snapshot.CaptureRecoveries} 次" : string.Empty)
            + (snapshot.SilentFor > TimeSpan.FromSeconds(3) ? $"｜连续静音 {snapshot.SilentFor.TotalSeconds:F0}s" : string.Empty)
            + failureLine;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private bool HasAllApiKeys()
    {
        var providers = _configuration.Providers;
        return providers.Asr.HasApiKey
            && providers.Mt.HasApiKey
            && (!_configuration.Audio.Output.Speak || providers.Tts.HasApiKey);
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

        if (_configuration.Audio.Output.Speak && !providers.Tts.HasApiKey)
        {
            missing.Add("合成");
        }

        return $"还缺这些密钥（{string.Join("、", missing)}）：点「设置」填入并保存即可开始会话（也支持用环境变量提供）。";
    }

    /// <summary>
    /// 停止时按配置写会话记录（FR-506）：一行一段的 TSV 与同前缀的逐段 JSONL（FR-702）；
    /// 关闭时不产生任何文件，0 段也不写空文件。
    /// </summary>
    private string? TryWriteSessionRecord(VoiceSessionSnapshot snapshot)
    {
        if (!_sessionLogActive)
        {
            return null;
        }

        // 空会话（0 段字幕）不生成文件：没有内容可回看，也不该在记录目录里留下空文件。
        if (snapshot.SegmentSummaries.Count == 0)
        {
            return null;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VoiceTranslator",
                "records");
            Directory.CreateDirectory(directory);

            // 文件名主干由会话标识派生（E-1 R-1）：TSV 与 JSONL 同主干，导出时保持同一文件名（R-4）。
            var path = Path.Combine(directory, SessionLatencyExport.TsvFileNameFor(snapshot.SessionId));
            var metadata = new SessionRecordMetadata(
                _sessionStartedAt,
                snapshot.InputSource,
                _configuration.Ui.SourceLanguage.ToConfigurationValue(),
                snapshot.CaptureDevice);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(
                path,
                SessionRecordFormatter.ToTsv(metadata, snapshot.SegmentSummaries),
                utf8NoBom);

            // FR-702：同样的段打点再写一份 JSONL（session / segment / summary），供口径取证与独立复算。
            var latencyPath = Path.Combine(directory, SessionLatencyExport.FileNameFor(snapshot.SessionId));
            var latencyMetadata = SessionLatencyExport.CreateMetadata(
                _sessionConfiguration ?? _configuration,
                snapshot.SessionId,
                _sessionStartedAt,
                snapshot.InputSource,
                snapshot.CaptureDevice);
            File.WriteAllText(
                latencyPath,
                SessionLatencyExport.BuildJsonl(
                    latencyMetadata,
                    snapshot.Segments,
                    (int)snapshot.SubmittedSegments),
                utf8NoBom);
            _lastLatencyRecordPath = latencyPath;

            LastRecordPath = path;
            HasRecord = true;
            RecordFileName = Path.GetFileName(path);
            SettingsHint = $"会话记录已保存：{RecordFileName}";
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetAlert($"会话记录保存失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>把最近一次会话记录复制到用户选择的位置（导出按钮调用）：TSV 与同前缀 JSONL 一起复制。</summary>
    public void ExportRecordTo(string destination)
    {
        if (LastRecordPath is not { } source)
        {
            return;
        }

        try
        {
            File.Copy(source, destination, overwrite: true);

            if (_lastLatencyRecordPath is { } latencySource && File.Exists(latencySource))
            {
                // E-1 R-4：JSONL 与记录同目录、保持原名（不追加序号/时间戳），否则 R-2 的 stem 配对会失效。
                var latencyDestination = Path.Combine(
                    Path.GetDirectoryName(destination) ?? string.Empty,
                    Path.GetFileName(latencySource));
                File.Copy(latencySource, latencyDestination, overwrite: true);
            }

            SettingsHint = $"会话记录已导出：{destination}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetAlert($"导出会话记录失败：{ex.Message}");
        }
    }

    private SubtitleMode ResolveSubtitleMode() =>
        SubtitleModeExtensions.TryParse(SubtitleModeOption.Value, out var mode)
            ? mode
            : SubtitleMode.TranslationOnly;

    private Language ResolveLanguage() =>
        LanguageConfigurationExtensions.TryParse(LanguageOption.Value, out var language) ? language : Language.En;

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
