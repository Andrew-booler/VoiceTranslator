using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// 配置校验纯函数：给一份配置求告警（带稳定编号），保存后即可重新求值，用于刷新界面告警与日志。
/// </summary>
public sealed class ConfigurationValidatorTests
{
    private static AppConfiguration WithInput(string source, string app) => AppConfiguration.Default with
    {
        Audio = AppConfiguration.Default.Audio with
        {
            Input = new AudioInputConfiguration { Source = source, App = app },
        },
        Providers = AppConfiguration.Default.Providers with
        {
            Asr = AppConfiguration.Default.Providers.Asr with { ApiKey = "asr", ApiKeySource = ApiKeySource.UserFile },
            Mt = AppConfiguration.Default.Providers.Mt with { ApiKey = "mt", ApiKeySource = ApiKeySource.UserFile },
        },
    };

    [Fact]
    public void App_Source_Without_App_Name_Warns_And_Falls_Back_To_System()
    {
        var result = ConfigurationValidator.Sanitize(WithInput("app", string.Empty));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal("audio.input.app", warning.Id);
        Assert.Contains("audio.input.app 为空", warning.Message, StringComparison.Ordinal);
        Assert.Equal(AudioInputConfiguration.DefaultSource, result.Configuration.Audio.Input.Source);
    }

    [Fact]
    public void Filling_The_App_Name_Resolves_The_Same_Warning_Id()
    {
        // 保存后再求值：同一条告警消失（界面与日志按 Id 配对）。
        var before = ConfigurationValidator.Validate(WithInput("app", string.Empty));
        var after = ConfigurationValidator.Validate(WithInput("app", "msedge"));

        Assert.Contains(before, warning => warning.Id == "audio.input.app");
        Assert.DoesNotContain(after, warning => warning.Id == "audio.input.app");
        Assert.Empty(after);
    }

    [Fact]
    public void Tts_Key_Warning_Only_When_Speaking()
    {
        var silent = WithInput("system", string.Empty);
        Assert.Empty(ConfigurationValidator.Validate(silent));

        var speaking = silent with
        {
            Audio = silent.Audio with
            {
                Output = silent.Audio.Output with { Speak = true },
            },
        };
        var warning = Assert.Single(ConfigurationValidator.Validate(speaking));
        Assert.Equal("providers.tts.apiKey", warning.Id);
    }

    [Fact]
    public void Out_Of_Range_Values_Fall_Back_With_Stable_Key_Ids()
    {
        var baseConfiguration = WithInput("system", string.Empty);
        var configuration = baseConfiguration with
        {
            Audio = baseConfiguration.Audio with
            {
                Output = baseConfiguration.Audio.Output with { Volume = 3 },
                Vad = baseConfiguration.Audio.Vad with { EndSilenceMs = 9999 },
            },
        };

        var result = ConfigurationValidator.Sanitize(configuration);

        Assert.Contains(result.Warnings, warning => warning.Id == "audio.output.volume");
        Assert.Contains(result.Warnings, warning => warning.Id == "audio.vad.endSilenceMs");
        Assert.Equal(AudioOutputConfiguration.DefaultVolume, result.Configuration.Audio.Output.Volume);
        Assert.Equal(AudioVadConfiguration.DefaultEndSilenceMs, result.Configuration.Audio.Vad.EndSilenceMs);
    }

    [Fact]
    public void Loader_File_Warnings_Are_Marked_As_Needing_Restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vt-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var result = ConfigurationLoader.Load(new ConfigurationLoadOptions
            {
                BaseConfigurationPath = Path.Combine(directory, "appsettings.json"),
                UserConfigurationPath = Path.Combine(directory, "appsettings.Local.json"),
                ReadEnvironmentVariable = _ => null,
            });

            var missing = result.Warnings.Single(warning => warning.Id == "config.base-missing");
            Assert.True(missing.RequiresRestart);
            Assert.Contains("重启后生效", missing.DisplayText, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
