namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 日志目录选择：优先软件所在目录（安装/解压目录）下的 <c>logs</c>；
/// 该目录不可写（例如装在 Program Files 且未提权）时回退到用户本地目录，并在启动日志里明确记录回退原因。
/// </summary>
public static class LogDirectoryResolver
{
    public const string FolderName = "logs";

    /// <summary>回退目录：%LOCALAPPDATA%\VoiceTranslator\logs。</summary>
    public static string DefaultFallbackDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VoiceTranslator",
        FolderName);

    /// <param name="baseDirectory">软件所在目录（AppContext.BaseDirectory）。</param>
    /// <param name="fallbackDirectory">软件目录不可写时的回退目录。</param>
    /// <param name="canWrite">可写探测；测试可注入，生产用真实写探测。</param>
    /// <returns>可用目录与是否发生了回退；两者都不可写时目录为 null。</returns>
    public static (string? Directory, bool FellBack) Resolve(
        string baseDirectory,
        string fallbackDirectory,
        Func<string, bool>? canWrite = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackDirectory);
        var probe = canWrite ?? CanWrite;

        var primary = Path.Combine(baseDirectory, FolderName);
        if (probe(primary))
        {
            return (primary, false);
        }

        return probe(fallbackDirectory) ? (fallbackDirectory, true) : (null, true);
    }

    /// <summary>
    /// 只读查找「已经存在」的日志目录（FR-701）：优先软件目录下的 <c>logs</c>，其次回退目录；
    /// 都不存在时返回 null。**不建目录、不做写探测**——未启用日志时界面只允许看，不允许有副作用。
    /// </summary>
    public static string? FindExistingDirectory(string baseDirectory, string fallbackDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackDirectory);

        var primary = Path.Combine(baseDirectory, FolderName);
        if (Directory.Exists(primary))
        {
            return primary;
        }

        return Directory.Exists(fallbackDirectory) ? fallbackDirectory : null;
    }

    /// <summary>真实写探测：建目录、写一个临时文件、删掉；任何失败都视为不可写。</summary>
    public static bool CanWrite(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".vt-write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.Security.SecurityException
                                       or NotSupportedException
                                       or ArgumentException)
        {
            return false;
        }
    }
}
