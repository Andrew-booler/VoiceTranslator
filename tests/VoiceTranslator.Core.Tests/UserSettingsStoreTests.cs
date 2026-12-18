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

    private ConfigurationLoadResult Load() => ConfigurationLoader.Load(new ConfigurationLoadOptions
    {
        BaseConfigurationPath = _basePath,
        UserConfigurationPath = _userPath,
        ReadEnvironmentVariable = _ => null,
    });
}
