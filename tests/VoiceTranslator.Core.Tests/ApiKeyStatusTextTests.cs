using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Core.Tests;

public sealed class ApiKeyStatusTextTests
{
    [Fact]
    public void Not_Configured_Mentions_Environment_Variable()
    {
        var text = ApiKeyStatusText.Describe(null, ApiKeySource.NotConfigured, ConfigurationLoader.AsrApiKeyVariable);

        Assert.Contains("未配置", text, StringComparison.Ordinal);
        Assert.Contains(ConfigurationLoader.AsrApiKeyVariable, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_Long_Key_Shows_Only_Tail_And_Source()
    {
        const string key = "sk-abcdefghijklmnop-wxyz";

        var text = ApiKeyStatusText.Describe(key, ApiKeySource.UserFile, ConfigurationLoader.MtApiKeyVariable);

        Assert.Contains("已配置", text, StringComparison.Ordinal);
        Assert.Contains("wxyz", text, StringComparison.Ordinal);
        Assert.Contains(ApiKeySource.UserFile.ToDisplayName(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_Short_Key_Is_Not_Partially_Revealed()
    {
        const string key = "short-abc";

        var text = ApiKeyStatusText.Describe(key, ApiKeySource.EnvironmentVariable, ConfigurationLoader.TtsApiKeyVariable);

        Assert.Contains("已配置", text, StringComparison.Ordinal);
        Assert.Contains("不回显", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", text, StringComparison.Ordinal);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Blank_Key_Is_Treated_As_Not_Configured()
    {
        var text = ApiKeyStatusText.Describe("   ", ApiKeySource.UserFile, ConfigurationLoader.AsrApiKeyVariable);

        Assert.Contains("未配置", text, StringComparison.Ordinal);
    }
}
