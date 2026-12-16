using VoiceTranslator.Core.Configuration;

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
        Assert.Contains(result.Warnings, warning => warning.Contains("未找到基础配置", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("providers.asr.apiKey", StringComparison.Ordinal));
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
        Assert.Contains(result.Warnings, warning => warning.Contains("用户配置", StringComparison.Ordinal)
            && warning.Contains("解析失败", StringComparison.Ordinal));
    }

    [Fact]
    public void Tencent_Asr_Without_AppId_Warns()
    {
        WriteFile(BasePath, """{ "providers": { "asr": { "type": "tencent" } } }""");

        var result = Load();

        Assert.Contains(result.Warnings, warning => warning.Contains("providers.asr.appId", StringComparison.Ordinal));
    }

    [Fact]
    public void Default_AliYun_Asr_Does_Not_Require_AppId()
    {
        var result = Load();

        Assert.Equal("aliyun", result.Configuration.Providers.Asr.Type);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("providers.asr.appId", StringComparison.Ordinal));
    }

    [Fact]
    public void Non_Positive_Tts_Speed_Falls_Back_To_Default()
    {
        WriteFile(BasePath, """{ "providers": { "tts": { "speed": 0 } } }""");

        var result = Load();

        Assert.Equal(TtsConfiguration.DefaultSpeed, result.Configuration.Providers.Tts.Speed);
        Assert.Contains(result.Warnings, warning => warning.Contains("providers.tts.speed", StringComparison.Ordinal));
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

    private ConfigurationLoadResult Load() => ConfigurationLoader.Load(new ConfigurationLoadOptions
    {
        BaseConfigurationPath = BasePath,
        UserConfigurationPath = UserPath,
        ReadEnvironmentVariable = name => _environment.TryGetValue(name, out var value) ? value : null,
    });

    private static void WriteFile(string path, string content) => File.WriteAllText(path, content);
}
