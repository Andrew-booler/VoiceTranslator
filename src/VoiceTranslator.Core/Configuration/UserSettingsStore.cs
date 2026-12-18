using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 界面设置的持久化（FR-601、FR-603）：把设置项写入用户配置文件，保留文件里已有的其它键（含未在本界面暴露的键）。
/// 密钥只有用户**在设置窗口里新填**时才写（<see cref="ProviderApiKeys"/>），其余情况一律不动原值（NFR-08）。
/// 写入的内容在下次会话/下次启动时由 <see cref="ConfigurationLoader"/> 读回，因此生效时机统一为「下次会话生效」。
/// </summary>
public static class UserSettingsStore
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// 保存界面设置。文件不存在时创建；文件损坏时抛出 <see cref="InvalidOperationException"/> 而不覆盖，
    /// 避免把用户已有的密钥一起丢掉（FR-601「配置损坏时回退默认值并提示」由调用方提示）。
    /// <paramref name="apiKeys"/> 非空时把用户新填的密钥一并写入（为 null 的供应商不动）。
    /// </summary>
    public static void Save(string path, AppConfiguration configuration, ProviderApiKeys? apiKeys = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(configuration);

        var root = ReadRootMerged(path);

        WriteSettings(root, configuration);

        if (apiKeys is not null)
        {
            WriteApiKey(root, "asr", apiKeys.Asr);
            WriteApiKey(root, "mt", apiKeys.Mt);
            WriteApiKey(root, "tts", apiKeys.Tts);
        }

        WriteAllTextAtomic(path, root.ToJsonString(WriteOptions));
    }

    /// <summary>
    /// 恢复默认设置（界面上的「恢复默认设置」）：只把本界面暴露的设置项写回内置默认值，
    /// <c>providers.*.apiKey</c> 与文件里的其它键（包括界面没暴露的键）一律保持原样（NFR-08）。
    /// </summary>
    public static void ResetToDefaults(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var root = ReadRootMerged(path);
        WriteSettings(root, AppConfiguration.Default);
        WriteAllTextAtomic(path, root.ToJsonString(WriteOptions));
    }

    /// <summary>
    /// 删除已保存的密钥（设置窗口的「删除已保存的 API Key」）：只移除
    /// <c>providers.asr/mt/tts.apiKey</c> 三个值，其余配置（含界面没暴露的键）原样保留。
    /// 环境变量提供的密钥不在此文件里，不受影响。
    /// </summary>
    public static void RemoveApiKeys(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var root = ReadRootMerged(path);
        foreach (var provider in ApiKeyProviders)
        {
            if (root["providers"] is JsonObject providers && providers[provider] is JsonObject section)
            {
                section.Remove("apiKey");
            }
        }

        WriteAllTextAtomic(path, root.ToJsonString(WriteOptions));
    }

    /// <summary>支持在此文件里保存密钥的供应商（与 <see cref="ProviderApiKeys"/> 对应）。</summary>
    public static IReadOnlyList<string> ApiKeyProviders { get; } = ["asr", "mt", "tts"];

    /// <summary>把界面设置项写入根节点；不碰 providers（密钥只由 <see cref="WriteApiKey"/> 处理）。</summary>
    private static void WriteSettings(JsonObject root, AppConfiguration configuration)
    {
        Target(root, "audio", "input")["source"] = configuration.Audio.Input.Source;
        Target(root, "audio", "input")["app"] = configuration.Audio.Input.App;
        Target(root, "audio", "vad")["speechThresholdDbfs"] = configuration.Audio.Vad.SpeechThresholdDbfs;
        Target(root, "audio", "vad")["endSilenceMs"] = configuration.Audio.Vad.EndSilenceMs;
        Target(root, "audio", "output")["volume"] = configuration.Audio.Output.Volume;
        Target(root, "audio", "output")["mute"] = configuration.Audio.Output.Mute;
        Target(root, "audio", "output")["speak"] = configuration.Audio.Output.Speak;
        Target(root, "audio", "output")["ducking"] = configuration.Audio.Output.Ducking;
        Target(root, "audio", "output")["channelBias"] = configuration.Audio.Output.ChannelBias;
        Target(root, "audio", "echo")["enabled"] = configuration.Audio.Echo.Enabled;
        Target(root, "ui")["subtitles"] = configuration.Ui.Subtitles.ToConfigurationValue();
        Target(root, "ui")["sourceLanguage"] = configuration.Ui.SourceLanguage.ToConfigurationValue();
        Target(root, "ui")["sessionLog"] = configuration.Ui.SessionLog;
        Target(root, "diagnostics")["debug"] = configuration.Diagnostics.Debug;
    }

    private static JsonObject ReadRootMerged(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return ReadRoot(path);
    }

    /// <summary>只在用户确实填了新密钥时覆盖该供应商的 apiKey；未填则保持文件原值。</summary>
    private static void WriteApiKey(JsonObject root, string provider, string? apiKey)
    {
        if (apiKey is null)
        {
            return;
        }

        Target(root, "providers", provider)["apiKey"] = apiKey;
    }

    /// <summary>
    /// 先写同目录临时文件再替换：写一半失败时原文件仍然可用，不会把已有密钥弄丢。
    /// </summary>
    private static void WriteAllTextAtomic(string path, string content)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件删不掉不影响结果：真正的配置已经写好或已回退到原文件。
                }
            }
        }
    }

    private static JsonObject ReadRoot(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path), nodeOptions: null, DocumentOptions) as JsonObject
                ?? throw new InvalidOperationException($"用户配置 {path} 的根节点不是对象，未写入。");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"用户配置 {path} 解析失败，未写入以免覆盖现有内容：{ex.Message}", ex);
        }
    }

    /// <summary>取（必要时创建）多层对象节点；非对象节点就地替换。</summary>
    private static JsonObject Target(JsonObject root, params string[] path)
    {
        var current = root;
        foreach (var name in path)
        {
            if (current[name] is not JsonObject child)
            {
                child = new JsonObject();
                current[name] = child;
            }

            current = child;
        }

        return current;
    }
}
