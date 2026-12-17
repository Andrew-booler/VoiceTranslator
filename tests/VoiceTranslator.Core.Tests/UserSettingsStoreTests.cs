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
