using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

public sealed class ConfigurationLoaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vt-config-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _environment = new();

    public ConfigurationLoaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string BasePath => Path.Combine(_directory, "appsettings.json");

    private string UserPath => Path.Combine(_directory, "appsettings.Local.json");

    [Fact]
    public void Load_Without_Files_Falls_Back_To_BuiltIn_Defaults()
    {
        var result = Load();

        Assert.False(result.BaseFileLoaded);
        Assert.False(result.UserFileLoaded);
        Assert.Equal(AsrConfiguration.DefaultType, result.Configuration.Providers.Asr.Type);
        Assert.Equal(MtConfiguration.DefaultType, result.Configuration.Providers.Mt.Type);
        Assert.Equal(TtsConfiguration.DefaultType, result.Configuration.Providers.Tts.Type);
        Assert.Equal(TtsConfiguration.DefaultSpeed, result.Configuration.Providers.Tts.Speed);
        Assert.Equal(ApiKeySource.NotConfigured, result.Configuration.Providers.Asr.ApiKeySource);
        Assert.False(result.Configuration.Providers.Asr.HasApiKey);
        Assert.False(result.AllApiKeysConfigured);
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("未找到基础配置", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("providers.asr.apiKey", StringComparison.Ordinal));
    }

    [Fact]
    public void Base_File_Api_Key_Is_Reported_As_Base_File_Source()
    {
        WriteFile(BasePath, """
            {
              "providers": {
                "asr": { "apiKey": "base-asr-key" },
                "mt": { "apiKey": "base-mt-key" },
                "tts": { "apiKey": "base-tts-key" }
              }
            }
            """);

        var result = Load();

        Assert.True(result.BaseFileLoaded);
        Assert.Equal(ApiKeySource.BaseFile, result.Configuration.Providers.Asr.ApiKeySource);
        Assert.True(result.AllApiKeysConfigured);
    }

    [Fact]
    public void Environment_Variable_Overrides_Base_File()
    {
        WriteFile(BasePath, """{ "providers": { "asr": { "apiKey": "base-asr-key" } } }""");
        _environment[ConfigurationLoader.AsrApiKeyVariable] = "env-asr-key";

        var result = Load();

        Assert.Equal("env-asr-key", result.Configuration.Providers.Asr.ApiKey);
        Assert.Equal(ApiKeySource.EnvironmentVariable, result.Configuration.Providers.Asr.ApiKeySource);
    }

    [Fact]
    public void User_File_Overrides_Environment_And_Base_File()
    {
        WriteFile(BasePath, """{ "providers": { "asr": { "type": "base-type", "apiKey": "base-asr-key" } } }""");
        WriteFile(UserPath, """{ "providers": { "asr": { "type": "stub", "apiKey": "user-asr-key" } } }""");
        _environment[ConfigurationLoader.AsrApiKeyVariable] = "env-asr-key";

        var result = Load();

        Assert.True(result.UserFileLoaded);
        Assert.Equal("user-asr-key", result.Configuration.Providers.Asr.ApiKey);
        Assert.Equal(ApiKeySource.UserFile, result.Configuration.Providers.Asr.ApiKeySource);
        Assert.Equal("stub", result.Configuration.Providers.Asr.Type);
    }

    [Fact]
    public void Empty_User_Api_Key_Does_Not_Override_Environment()
    {
        WriteFile(UserPath, """{ "providers": { "mt": { "apiKey": "   " } } }""");
        _environment[ConfigurationLoader.MtApiKeyVariable] = "env-mt-key";

        var result = Load();

        Assert.Equal("env-mt-key", result.Configuration.Providers.Mt.ApiKey);
        Assert.Equal(ApiKeySource.EnvironmentVariable, result.Configuration.Providers.Mt.ApiKeySource);
    }

    [Fact]
    public void Corrupt_User_File_Falls_Back_To_Environment_And_Warns()
    {
        WriteFile(UserPath, "{ \"providers\": { \"asr\": ");
        _environment[ConfigurationLoader.AsrApiKeyVariable] = "env-asr-key";

        var result = Load();

        Assert.False(result.UserFileLoaded);
        Assert.Equal("env-asr-key", result.Configuration.Providers.Asr.ApiKey);
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("用户配置", StringComparison.Ordinal)
            && warning.Message.Contains("解析失败", StringComparison.Ordinal));
    }

    [Fact]
    public void Tencent_Asr_Without_AppId_Warns()
    {
        WriteFile(BasePath, """{ "providers": { "asr": { "type": "tencent" } } }""");

        var result = Load();

        Assert.Contains(result.Warnings, warning => warning.Message.Contains("providers.asr.appId", StringComparison.Ordinal));
    }

    [Fact]
    public void Default_AliYun_Asr_Does_Not_Require_AppId()
    {
        var result = Load();

        Assert.Equal("aliyun", result.Configuration.Providers.Asr.Type);
        Assert.DoesNotContain(result.Warnings, warning => warning.Message.Contains("providers.asr.appId", StringComparison.Ordinal));
    }

    [Fact]
    public void Non_Positive_Tts_Speed_Falls_Back_To_Default()
    {
        WriteFile(BasePath, """{ "providers": { "tts": { "speed": 0 } } }""");

        var result = Load();

        Assert.Equal(TtsConfiguration.DefaultSpeed, result.Configuration.Providers.Tts.Speed);
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("providers.tts.speed", StringComparison.Ordinal));
    }

    [Fact]
    public void Default_User_Configuration_Path_Is_Under_AppData_VoiceTranslator()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VoiceTranslator",
            "appsettings.Local.json");

        Assert.Equal(expected, ConfigurationLoadOptions.DefaultUserConfigurationPath());
    }

    [Fact]
    public void Tts_Concurrency_Is_Bounded_To_Two()
    {
        Assert.Equal(1, Load().Configuration.Providers.Tts.Concurrency);

        WriteFile(BasePath, """{ "providers": { "tts": { "concurrency": 2 } } }""");
        Assert.Equal(2, Load().Configuration.Providers.Tts.Concurrency);

        WriteFile(BasePath, """{ "providers": { "tts": { "concurrency": 3 } } }""");
        var result = Load();

        Assert.Equal(TtsConfiguration.DefaultConcurrency, result.Configuration.Providers.Tts.Concurrency);
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("providers.tts.concurrency", StringComparison.Ordinal));
    }

    [Fact]
    public void Audio_Defaults_Match_Design_Table()
    {
        var audio = Load().Configuration.Audio;

        Assert.Equal(AudioInputConfiguration.DefaultSource, audio.Input.Source);
        Assert.Equal(string.Empty, audio.Input.Device);
        Assert.Equal(30, audio.Capture.BufferSeconds);
        Assert.Equal(-45, audio.Vad.SpeechThresholdDbfs);
        Assert.Equal(500, audio.Vad.EndSilenceMs);
        Assert.Equal(300, audio.Vad.FirstSegmentEndSilenceMs);
        Assert.Equal(15000, audio.Vad.MaxSegmentMs);
        Assert.Equal(300, audio.Vad.MinSpeechMs);
        Assert.Equal(200, audio.Vad.PreRollMs);
        Assert.Equal(-50, audio.Vad.SilenceGateDbfs);
        Assert.Equal(3000, audio.Vad.SilenceGateHoldMs);
        Assert.Equal(1.0, audio.Output.Volume);
        Assert.False(audio.Output.Mute);
        Assert.False(audio.Output.Speak);
        Assert.Equal(5000, audio.Output.BacklogMaxAudioMs);
        Assert.Equal(3, audio.Output.BacklogMaxSegments);
        Assert.True(audio.Echo.Enabled);
        Assert.Equal(100, audio.Echo.WindowLeadGuardMs);
        Assert.Equal(500, audio.Echo.WindowTailGuardMs);
        Assert.Equal(0.8, audio.Echo.TextSimilarityThreshold);
        Assert.Equal(15000, audio.Echo.TextLookbackMs);
    }

    [Fact]
    public void Audio_Keys_Are_Read_From_Base_File()
    {
        WriteFile(BasePath, """
            {
              "audio": {
                "input": { "source": "microphone", "device": "USB Mic" },
                "capture": { "bufferSeconds": 45 },
                "vad": {
                  "speechThresholdDbfs": -38.5,
                  "endSilenceMs": 800,
                  "firstSegmentEndSilenceMs": 250,
                  "maxSegmentMs": 12000,
                  "minSpeechMs": 400,
                  "preRollMs": 150,
                  "silenceGateDbfs": -55,
                  "silenceGateHoldMs": 2000
                },
                "output": {
                  "device": "Speakers",
                  "volume": 0.6,
                  "mute": true,
                  "speak": false,
                  "backlogMaxAudioMs": 8000,
                  "backlogMaxSegments": 5
                },
                "echo": {
                  "enabled": false,
                  "windowLeadGuardMs": 50,
                  "windowTailGuardMs": 700,
                  "textSimilarityThreshold": 0.9,
                  "textLookbackMs": 20000
                }
              }
            }
            """);

        var audio = Load().Configuration.Audio;

        Assert.Equal("microphone", audio.Input.Source);
        Assert.Equal("USB Mic", audio.Input.Device);
        Assert.Equal(45, audio.Capture.BufferSeconds);
        Assert.Equal(-38.5, audio.Vad.SpeechThresholdDbfs);
        Assert.Equal(800, audio.Vad.EndSilenceMs);
        Assert.Equal(250, audio.Vad.FirstSegmentEndSilenceMs);
        Assert.Equal(12000, audio.Vad.MaxSegmentMs);
        Assert.Equal(400, audio.Vad.MinSpeechMs);
        Assert.Equal(150, audio.Vad.PreRollMs);
        Assert.Equal(-55, audio.Vad.SilenceGateDbfs);
        Assert.Equal(2000, audio.Vad.SilenceGateHoldMs);
        Assert.Equal("Speakers", audio.Output.Device);
        Assert.Equal(0.6, audio.Output.Volume);
        Assert.True(audio.Output.Mute);
        Assert.False(audio.Output.Speak);
        Assert.Equal(8000, audio.Output.BacklogMaxAudioMs);
        Assert.Equal(5, audio.Output.BacklogMaxSegments);
        Assert.False(audio.Echo.Enabled);
        Assert.Equal(50, audio.Echo.WindowLeadGuardMs);
        Assert.Equal(700, audio.Echo.WindowTailGuardMs);
        Assert.Equal(0.9, audio.Echo.TextSimilarityThreshold);
        Assert.Equal(20000, audio.Echo.TextLookbackMs);
    }

    [Fact]
    public void Out_Of_Range_Audio_Values_Fall_Back_With_Warnings()
    {
        WriteFile(BasePath, """
            {
              "audio": {
                "input": { "source": "app" },
                "capture": { "bufferSeconds": 1 },
                "vad": { "endSilenceMs": 100, "silenceGateDbfs": -10 },
                "output": { "volume": 1.5, "backlogMaxSegments": 0 },
                "echo": { "textSimilarityThreshold": 0.2, "textLookbackMs": 100 }
              }
            }
            """);

        var result = Load();
        var audio = result.Configuration.Audio;

        Assert.Equal(AudioInputConfiguration.DefaultSource, audio.Input.Source);
        Assert.Equal(30, audio.Capture.BufferSeconds);
        Assert.Equal(500, audio.Vad.EndSilenceMs);
        Assert.Equal(-50, audio.Vad.SilenceGateDbfs);
        Assert.Equal(1.0, audio.Output.Volume);
        Assert.Equal(3, audio.Output.BacklogMaxSegments);
        Assert.Equal(0.8, audio.Echo.TextSimilarityThreshold);
        Assert.Equal(15000, audio.Echo.TextLookbackMs);

        foreach (var key in new[]
                 {
                     "audio.input.source", "audio.capture.bufferSeconds", "audio.vad.endSilenceMs",
                     "audio.vad.silenceGateDbfs", "audio.output.volume", "audio.output.backlogMaxSegments",
                     "audio.echo.textSimilarityThreshold", "audio.echo.textLookbackMs",
                 })
        {
            Assert.Contains(result.Warnings, warning => warning.Message.Contains(key, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Ui_Defaults_Use_Translation_Only_Subtitles()
    {
        var ui = Load().Configuration.Ui;

        Assert.Equal(SubtitleMode.TranslationOnly, ui.Subtitles);
        Assert.Equal(Language.En, ui.SourceLanguage);
        Assert.True(ui.SessionLog);
    }

    [Fact]
    public void Ui_Keys_Are_Read_From_Base_File()
    {
        WriteFile(BasePath, """{ "ui": { "subtitles": "bilingual", "sourceLanguage": "en", "sessionLog": false } }""");

        var ui = Load().Configuration.Ui;

        Assert.Equal(SubtitleMode.Bilingual, ui.Subtitles);
        Assert.Equal(Language.En, ui.SourceLanguage);
        Assert.False(ui.SessionLog);
    }

    [Fact]
    public void Invalid_Ui_Values_Fall_Back_With_Warnings()
    {
        WriteFile(BasePath, """{ "ui": { "subtitles": "karaoke", "sourceLanguage": "fr" } }""");

        var result = Load();

        Assert.Equal(SubtitleMode.TranslationOnly, result.Configuration.Ui.Subtitles);
        Assert.Equal(Language.En, result.Configuration.Ui.SourceLanguage);
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("ui.subtitles", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Message.Contains("ui.sourceLanguage", StringComparison.Ordinal));
    }

    [Fact]
    public void Audio_Vad_Defaults_Validate_Against_Segmenter()
    {
        var options = Load().Configuration.Audio.Vad.ToVadOptions();

        // 映射结果必须能被切句器接受（VoiceActivitySegmenter 的构造校验即 §8 的取值范围）。
        Assert.NotNull(new VoiceActivitySegmenter(options));
    }

    [Fact]
    public void Diagnostics_Debug_Is_Read_And_User_File_Overrides_Base()
    {
        Assert.False(Load().Configuration.Diagnostics.Debug);

        WriteFile(BasePath, """{ "diagnostics": { "debug": true } }""");
        Assert.True(Load().Configuration.Diagnostics.Debug);

        WriteFile(UserPath, """{ "diagnostics": { "debug": false } }""");
        Assert.False(Load().Configuration.Diagnostics.Debug);
    }

    private ConfigurationLoadResult Load() => ConfigurationLoader.Load(new ConfigurationLoadOptions
    {
        BaseConfigurationPath = BasePath,
        UserConfigurationPath = UserPath,
        ReadEnvironmentVariable = name => _environment.TryGetValue(name, out var value) ? value : null,
    });

    private static void WriteFile(string path, string content) => File.WriteAllText(path, content);
}
