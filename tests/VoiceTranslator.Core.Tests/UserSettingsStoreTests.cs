using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

public sealed class UserSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vt-settings-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _userPath;
    private readonly string _basePath;

    public UserSettingsStoreTests()
    {
        Directory.CreateDirectory(_directory);
        _userPath = Path.Combine(_directory, "appsettings.Local.json");
        _basePath = Path.Combine(_directory, "appsettings.json");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Save_Creates_User_File_With_Ui_And_Audio_Settings()
    {
        var configuration = AppConfiguration.Default with
        {
            Audio = AppConfiguration.Default.Audio with
            {
                Input = new AudioInputConfiguration { Source = "microphone" },
                Vad = new AudioVadConfiguration { SpeechThresholdDbfs = -38, EndSilenceMs = 800 },
                Output = new AudioOutputConfiguration { Volume = 0.6, Mute = true, Speak = false },
                Echo = new AudioEchoConfiguration { Enabled = false },
            },
            Ui = new UiConfiguration
            {
                Subtitles = SubtitleMode.Bilingual,
                SourceLanguage = Language.En,
                SessionLog = false,
            },
        };

        UserSettingsStore.Save(_userPath, configuration);

        var loaded = Load().Configuration;
        Assert.Equal("microphone", loaded.Audio.Input.Source);
        Assert.Equal(-38, loaded.Audio.Vad.SpeechThresholdDbfs);
        Assert.Equal(800, loaded.Audio.Vad.EndSilenceMs);
        Assert.Equal(0.6, loaded.Audio.Output.Volume);
        Assert.True(loaded.Audio.Output.Mute);
        Assert.False(loaded.Audio.Output.Speak);
        Assert.False(loaded.Audio.Echo.Enabled);
        Assert.Equal(SubtitleMode.Bilingual, loaded.Ui.Subtitles);
        Assert.Equal(Language.En, loaded.Ui.SourceLanguage);
        Assert.False(loaded.Ui.SessionLog);
    }

    [Fact]
    public void Save_Preserves_Existing_Api_Keys_And_Unknown_Keys()
    {
        File.WriteAllText(_userPath, """
            {
              "providers": { "asr": { "apiKey": "user-asr-key" } },
              "custom": { "keep": "me" }
            }
            """);

        UserSettingsStore.Save(_userPath, AppConfiguration.Default with
        {
            Ui = new UiConfiguration { Subtitles = SubtitleMode.Off },
        });

        var content = File.ReadAllText(_userPath);
        Assert.Contains("user-asr-key", content, StringComparison.Ordinal);
        Assert.Contains("\"keep\": \"me\"", content, StringComparison.Ordinal);

        var loaded = Load();
        Assert.Equal("user-asr-key", loaded.Configuration.Providers.Asr.ApiKey);
        Assert.Equal(SubtitleMode.Off, loaded.Configuration.Ui.Subtitles);
    }

    [Fact]
    public void Save_With_New_Api_Keys_Writes_Only_Those_And_Keeps_Other_Keys()
    {
        File.WriteAllText(_userPath, """
            {
              "providers": { "asr": { "apiKey": "old-asr" }, "mt": { "apiKey": "old-mt" } },
              "custom": { "keep": "me" }
            }
            """);

        UserSettingsStore.Save(
            _userPath,
            AppConfiguration.Default,
            ProviderApiKeys.FromInputs("  new-asr  ", null, "new-tts"));

        var content = File.ReadAllText(_userPath);
        Assert.Contains("new-asr", content, StringComparison.Ordinal);
        Assert.Contains("new-tts", content, StringComparison.Ordinal);
        Assert.Contains("old-mt", content, StringComparison.Ordinal);
        Assert.Contains("\"keep\": \"me\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("old-asr", content, StringComparison.Ordinal);

        // 只留用户配置文件，原子写的临时文件不残留。
        Assert.Single(Directory.GetFiles(_directory));

        var loaded = Load().Configuration.Providers;
        Assert.Equal("new-asr", loaded.Asr.ApiKey);
        Assert.Equal(ApiKeySource.UserFile, loaded.Asr.ApiKeySource);
        Assert.Equal("old-mt", loaded.Mt.ApiKey);
        Assert.Equal("new-tts", loaded.Tts.ApiKey);
        Assert.Equal(ApiKeySource.UserFile, loaded.Tts.ApiKeySource);
    }

    [Fact]
    public void Save_With_Blank_Api_Key_Input_Keeps_Existing_Keys()
    {
        File.WriteAllText(_userPath, """{ "providers": { "asr": { "apiKey": "old-asr" } } }""");

        var keys = ProviderApiKeys.FromInputs("   ", null, string.Empty);
        Assert.False(keys.HasAny);

        UserSettingsStore.Save(_userPath, AppConfiguration.Default, keys);

        Assert.Contains("old-asr", File.ReadAllText(_userPath), StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderApiKeys_ToString_Does_Not_Leak_Key_Values()
    {
        var text = ProviderApiKeys.FromInputs("secret-asr-value-0001", null, "secret-tts-value-0002").ToString();

        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("未改", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_Writes_Diagnostics_Debug_And_Keeps_Api_Keys()
    {
        File.WriteAllText(_userPath, """
            {
              "providers": { "asr": { "apiKey": "user-asr-key" } },
              "custom": { "keep": "me" }
            }
            """);

        UserSettingsStore.Save(_userPath, AppConfiguration.Default with
        {
            Diagnostics = new DiagnosticsConfiguration { Debug = true },
        });

        var content = File.ReadAllText(_userPath);
        Assert.Contains("\"debug\": true", content, StringComparison.Ordinal);
        Assert.Contains("user-asr-key", content, StringComparison.Ordinal);
        Assert.Contains("\"keep\": \"me\"", content, StringComparison.Ordinal);

        Assert.True(Load().Configuration.Diagnostics.Debug);
    }

    [Fact]
    public void Corrupt_User_File_Is_Not_Overwritten()
    {
        const string corrupt = "{ \"providers\": { \"asr\": ";
        File.WriteAllText(_userPath, corrupt);

        Assert.Throws<InvalidOperationException>(() => UserSettingsStore.Save(_userPath, AppConfiguration.Default));
        Assert.Equal(corrupt, File.ReadAllText(_userPath));
    }

    [Fact]
    public void Save_Persists_Input_App_Ducking_And_Channel_Bias()
    {
        // 回归：目标应用、播报时原声处理、播报声道以前只读不写，重开程序就被重置。
        UserSettingsStore.Save(_userPath, AppConfiguration.Default with
        {
            Audio = AppConfiguration.Default.Audio with
            {
                Input = new AudioInputConfiguration { Source = "app", App = "msedge" },
                Output = new AudioOutputConfiguration { Ducking = "duck", ChannelBias = "left" },
            },
        });

        var loaded = Load().Configuration;
        Assert.Equal("app", loaded.Audio.Input.Source);
        Assert.Equal("msedge", loaded.Audio.Input.App);
        Assert.Equal("duck", loaded.Audio.Output.Ducking);
        Assert.Equal("left", loaded.Audio.Output.ChannelBias);

        // 再存一次（等价于「退出重开后再保存」）不应把已保存的值丢掉。
        UserSettingsStore.Save(_userPath, loaded);
        var again = Load().Configuration;
        Assert.Equal("msedge", again.Audio.Input.App);
        Assert.Equal("duck", again.Audio.Output.Ducking);
        Assert.Equal("left", again.Audio.Output.ChannelBias);
    }

    [Fact]
    public void ResetToDefaults_Restores_Defaults_But_Keeps_Api_Keys_And_Unknown_Keys()
    {
        File.WriteAllText(_userPath, """
            {
              "providers": {
                "asr": { "apiKey": "user-asr-key", "appId": "keep-app-id" },
                "mt": { "apiKey": "user-mt-key" },
                "tts": { "apiKey": "user-tts-key" }
              },
              "custom": { "keep": "me" }
            }
            """);

        // 先写入一组非默认设置，再恢复默认。
        UserSettingsStore.Save(_userPath, AppConfiguration.Default with
        {
            Audio = AppConfiguration.Default.Audio with
            {
                Input = new AudioInputConfiguration { Source = "app", App = "msedge" },
                Output = new AudioOutputConfiguration { Volume = 0.3, Speak = true, Ducking = "mute", ChannelBias = "right" },
            },
            Ui = new UiConfiguration { Subtitles = SubtitleMode.Off, SessionLog = false },
            Diagnostics = new DiagnosticsConfiguration { Debug = true },
        });

        UserSettingsStore.ResetToDefaults(_userPath);

        var content = File.ReadAllText(_userPath);
        Assert.Contains("user-asr-key", content, StringComparison.Ordinal);
        Assert.Contains("user-mt-key", content, StringComparison.Ordinal);
        Assert.Contains("user-tts-key", content, StringComparison.Ordinal);
        Assert.Contains("keep-app-id", content, StringComparison.Ordinal);
        Assert.Contains("\"keep\": \"me\"", content, StringComparison.Ordinal);

        var loaded = Load().Configuration;
        Assert.Equal(AudioInputConfiguration.DefaultSource, loaded.Audio.Input.Source);
        Assert.Equal(string.Empty, loaded.Audio.Input.App);
        Assert.Equal(AudioOutputConfiguration.DefaultVolume, loaded.Audio.Output.Volume);
        Assert.False(loaded.Audio.Output.Speak);
        Assert.Equal(AudioOutputConfiguration.DefaultDucking, loaded.Audio.Output.Ducking);
        Assert.Equal(AudioOutputConfiguration.DefaultChannelBias, loaded.Audio.Output.ChannelBias);
        Assert.Equal(SubtitleMode.TranslationOnly, loaded.Ui.Subtitles);
        Assert.True(loaded.Ui.SessionLog);
        Assert.False(loaded.Diagnostics.Debug);

        // 三处密钥与来源都保持不变（NFR-08）。
        Assert.Equal("user-asr-key", loaded.Providers.Asr.ApiKey);
        Assert.Equal(ApiKeySource.UserFile, loaded.Providers.Asr.ApiKeySource);
        Assert.Equal("user-mt-key", loaded.Providers.Mt.ApiKey);
        Assert.Equal("user-tts-key", loaded.Providers.Tts.ApiKey);
    }

    [Fact]
    public void RemoveApiKeys_Deletes_Only_The_Three_Key_Values()
    {
        File.WriteAllText(_userPath, """
            {
              "providers": {
                "asr": { "apiKey": "user-asr-key", "appId": "keep-app-id" },
                "mt": { "apiKey": "user-mt-key" },
                "tts": { "apiKey": "user-tts-key", "voice": "keep-voice" }
              },
              "audio": { "input": { "source": "microphone" } },
              "custom": { "keep": "me" }
            }
            """);

        UserSettingsStore.RemoveApiKeys(_userPath);

        var content = File.ReadAllText(_userPath);
        Assert.DoesNotContain("user-asr-key", content, StringComparison.Ordinal);
        Assert.DoesNotContain("user-mt-key", content, StringComparison.Ordinal);
        Assert.DoesNotContain("user-tts-key", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\"apiKey\"", content, StringComparison.Ordinal);
        Assert.Contains("keep-app-id", content, StringComparison.Ordinal);
        Assert.Contains("keep-voice", content, StringComparison.Ordinal);
        Assert.Contains("\"keep\": \"me\"", content, StringComparison.Ordinal);
        Assert.Contains("\"source\": \"microphone\"", content, StringComparison.Ordinal);

        var loaded = Load().Configuration.Providers;
        Assert.False(loaded.Asr.HasApiKey);
        Assert.False(loaded.Mt.HasApiKey);
        Assert.False(loaded.Tts.HasApiKey);
        Assert.Equal(ApiKeySource.NotConfigured, loaded.Asr.ApiKeySource);
    }

    private ConfigurationLoadResult Load() => ConfigurationLoader.Load(new ConfigurationLoadOptions
    {
        BaseConfigurationPath = _basePath,
        UserConfigurationPath = _userPath,
        ReadEnvironmentVariable = _ => null,
    });
}
