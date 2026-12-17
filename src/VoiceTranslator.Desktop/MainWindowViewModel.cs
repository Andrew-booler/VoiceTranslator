using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NAudio.CoreAudioApi;
using VoiceTranslator.Core.Audio;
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
    private DateTimeOffset _sessionStartedAt;
    private bool _sessionLogActive;
    private bool _sessionSpeak;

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
    private bool _hasMuteHint;

    [ObservableProperty]
    private string _muteHintText = "系统静音：采集到的是静音，翻译暂时没有输出（会话仍在运行）。请取消系统静音，或打开字幕/会话记录查看已有内容。";

    [ObservableProperty]
    private string _settingsHint = "音量/静音立即生效；其余设置保存后下次会话生效（FR-603）。字幕模式切换对之后到达的字幕立即生效。";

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
    private bool _speakOutput = true;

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
            new ChoiceOption("duck", "压低原声（端点 -12dB）"),
            new ChoiceOption("mute", "静音原声（端点静音）"),
        };

        ChannelBiasOptions = new[]
        {
            new ChoiceOption("off", "不偏置（左右相同）"),
            new ChoiceOption("left", "译文仅左声道"),
            new ChoiceOption("right", "译文仅右声道"),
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
        TargetApp = _configuration.Audio.Input.App;
        RefreshAppOptions();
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

    /// <summary>Q-06 原声处理选项（off / duck / mute）。</summary>
    public IReadOnlyList<ChoiceOption> DuckingOptions { get; }

    /// <summary>播报声道偏置选项（off / left / right）。</summary>
    public IReadOnlyList<ChoiceOption> ChannelBiasOptions { get; }

    public IReadOnlyList<ChoiceOption> LanguageOptions { get; }

    public IReadOnlyList<ChoiceOption> SubtitleModeOptions { get; }

    /// <summary>最近一次自动保存的会话记录路径；为空时导出按钮禁用。</summary>
    public string? LastRecordPath { get; private set; }

    /// <summary>热键/托盘用：按当前状态开始或停止会话。</summary>
    public Task ToggleSessionAsync() => IsRunning ? StopAsync() : StartAsync();

    /// <summary>热键/托盘用：切换静音，运行中立即作用于播放器（FR-403、FR-503）。</summary>
    public void ToggleMute() => Mute = !Mute;

    partial void OnVolumeChanged(double value) => _session?.SetOutputVolume(value);

    partial void OnMuteChanged(bool value) => _session?.SetOutputMute(value);

    [RelayCommand]
    public async Task StartAsync()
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
            _sessionStartedAt = DateTimeOffset.Now;
            _sessionLogActive = _configuration.Ui.SessionLog;
            _sessionSpeak = _configuration.Audio.Output.Speak;
            HasMuteHint = false;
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
    public async Task StopAsync()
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
                TryWriteSessionRecord(snapshot);
            }
        }

        _pollTimer.Stop();
        _session = null;
        IsRunning = false;
        CanStart = true;
        CanStop = false;
        HasMuteHint = false;
        StatusText = "已停止";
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
        var audio = _configuration.Audio with
        {
            Input = _configuration.Audio.Input with { Source = InputSourceOption.Value, App = TargetApp.Trim() },
            Vad = _configuration.Audio.Vad with
            {
                SpeechThresholdDbfs = SpeechThresholdDbfs,
                EndSilenceMs = (int)Math.Round(EndSilenceMs),
            },
            Output = _configuration.Audio.Output with { Volume = Volume, Mute = Mute, Speak = SpeakOutput, Ducking = DuckingOption.Value, ChannelBias = ChannelBiasOption.Value },
            Echo = _configuration.Audio.Echo with { Enabled = EchoEnabled },
        };
        var ui = _configuration.Ui with
        {
            Subtitles = ResolveSubtitleMode(),
            SourceLanguage = ResolveLanguage(),
            SessionLog = SessionLogEnabled,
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
            NoAudioInput = running && snapshot.Elapsed > TimeSpan.FromSeconds(3) && snapshot.CaptureCallbacks == 0,
            // 有回调但连续 5 秒无有效信号：系统静音/音源没出声时也能提示，避免误判为正常（FR-105）。
            SilentInputFor = running && snapshot.CaptureCallbacks > 0 && snapshot.SilentFor > TimeSpan.FromSeconds(5)
                ? snapshot.SilentFor
                : null,
        };

        SetAlert(SessionHealthText.Alert(health) ?? snapshot.CaptureRecoveryHint ?? _startupAlert);
    }

    private string BuildStatusBar(VoiceSessionSnapshot? snapshot, bool running)
    {
        var providers = _configuration.Providers;
        var keys = "密钥来源："
            + $"ASR {providers.Asr.ApiKeySource.ToDisplayName()}｜"
            + $"MT {providers.Mt.ApiKeySource.ToDisplayName()}｜"
            + $"TTS {providers.Tts.ApiKeySource.ToDisplayName()}";
        var speak = (running ? _sessionSpeak : _configuration.Audio.Output.Speak) ? "播报" : "不播报（仅字幕）";

        if (snapshot is null)
        {
            return $"{keys}\n状态：空闲｜模式：{speak}｜音源：{InputSourceOption}｜语言：{LanguageOption}｜字幕：{SubtitleModeOption}"
                + $"｜音量 {Volume * 100:F0}%{(Mute ? "（静音）" : string.Empty)}{ChannelBiasText}";
        }

        var latest = snapshot.SegmentSummaries.LastOrDefault(segment => segment.Latency is not null);
        var latency = latest?.Latency is { } value ? $"{value.TotalMilliseconds:F0}ms" : "无";
        var device = string.IsNullOrWhiteSpace(snapshot.CaptureDevice) ? "（启动中）" : snapshot.CaptureDevice;
        var state = snapshot.Failure is not null ? "异常" : running ? "运行中" : "已停止";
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

        return keys
            + $"\n状态：{state} {elapsed}｜模式：{speak}｜音源：{snapshot.InputSource}｜采集设备：{device}"
            + $"｜音量 {Volume * 100:F0}%{(Mute ? "（静音）" : string.Empty)}{ChannelBiasText}｜最近 SL：{latency}"
            + $"\n计数：提交 {snapshot.SubmittedSegments} / 在飞 {snapshot.PendingSegments} / 回声命中 {snapshot.EchoSuppressedCount}"
            + $" / 积压丢弃 {snapshot.BacklogDrops} / 阶段暂停丢弃 {snapshot.StagePausedDrops} / 通道未提交丢弃 {snapshot.UnsubmittedDropped}"
            + (snapshot.CaptureRecoveries > 0 ? $" / 设备重建 {snapshot.CaptureRecoveries}" : string.Empty)
            + (snapshot.SilentFor > TimeSpan.FromSeconds(5) ? $" / 连续静音 {snapshot.SilentFor.TotalSeconds:F0}s" : string.Empty)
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

        return $"密钥未齐备（{string.Join("、", missing)}）：请把密钥写入用户配置或设置环境变量后重启程序；"
            + "可用 --verify-config 查看各密钥来源（FR-602）。";
    }

    /// <summary>停止时按配置写会话记录（FR-506）：TSV，一行一段；关闭时不产生任何文件。</summary>
    private void TryWriteSessionRecord(VoiceSessionSnapshot snapshot)
    {
        if (!_sessionLogActive)
        {
            return;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VoiceTranslator",
                "records");
            Directory.CreateDirectory(directory);

            var path = Path.Combine(directory, $"session-{_sessionStartedAt:yyyyMMdd-HHmmss}.tsv");
            var metadata = new SessionRecordMetadata(
                _sessionStartedAt,
                snapshot.InputSource,
                _configuration.Ui.SourceLanguage.ToConfigurationValue(),
                snapshot.CaptureDevice);
            File.WriteAllText(
                path,
                SessionRecordFormatter.ToTsv(metadata, snapshot.SegmentSummaries),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            LastRecordPath = path;
            HasRecord = true;
            SettingsHint = $"会话记录已保存：{path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetAlert($"会话记录保存失败：{ex.Message}");
        }
    }

    /// <summary>把最近一次会话记录复制到用户选择的位置（导出按钮调用）。</summary>
    public void ExportRecordTo(string destination)
    {
        if (LastRecordPath is not { } source)
        {
            return;
        }

        try
        {
            File.Copy(source, destination, overwrite: true);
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
