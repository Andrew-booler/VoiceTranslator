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

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var root = ReadRoot(path);

        Target(root, "audio", "input")["source"] = configuration.Audio.Input.Source;
        Target(root, "audio", "vad")["speechThresholdDbfs"] = configuration.Audio.Vad.SpeechThresholdDbfs;
        Target(root, "audio", "vad")["endSilenceMs"] = configuration.Audio.Vad.EndSilenceMs;
        Target(root, "audio", "output")["volume"] = configuration.Audio.Output.Volume;
        Target(root, "audio", "output")["mute"] = configuration.Audio.Output.Mute;
        Target(root, "audio", "output")["speak"] = configuration.Audio.Output.Speak;
        Target(root, "audio", "echo")["enabled"] = configuration.Audio.Echo.Enabled;
        Target(root, "ui")["subtitles"] = configuration.Ui.Subtitles.ToConfigurationValue();
        Target(root, "ui")["sourceLanguage"] = configuration.Ui.SourceLanguage.ToConfigurationValue();
        Target(root, "ui")["sessionLog"] = configuration.Ui.SessionLog;
        Target(root, "diagnostics")["debug"] = configuration.Diagnostics.Debug;

        if (apiKeys is not null)
        {
            WriteApiKey(root, "asr", apiKeys.Asr);
            WriteApiKey(root, "mt", apiKeys.Mt);
            WriteApiKey(root, "tts", apiKeys.Tts);
        }

        WriteAllTextAtomic(path, root.ToJsonString(WriteOptions));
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
