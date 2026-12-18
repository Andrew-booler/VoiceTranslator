using System.Globalization;
using System.Text;

namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 滚动文件落盘（FR-701）。文件布局与上限：
/// <list type="bullet">
/// <item><c>runtime.log</c> + <c>runtime.1.log</c>～<c>runtime.3.log</c>：单文件 2MiB、共 4 份（8MiB）。</item>
/// <item><c>errors.log</c> + <c>errors.1.log</c>：单文件 1MiB、共 2 份（2MiB）；Warn/Error 同时写这里，
/// 主日志滚动不会带走失败与异常。</item>
/// <item>总预算 10MiB：启动与每次滚动后按预算从最旧的归档开始删除，只处理本应用命名的文件。</item>
/// </list>
/// 写入只由 <see cref="RuntimeLogger"/> 的单一写线程调用；为容纳「错误直写」兜底路径，内部仍加锁。
/// </summary>
public sealed class RollingFileLogSink : IRuntimeLogSink
{
    private readonly object _sync = new();
    private readonly RuntimeLogOptions _options;
    private readonly string _mainPath;
    private readonly string _errorPath;

    private FileStream? _main;
    private FileStream? _error;
    private long _mainBytes;
    private long _errorBytes;
    private bool _disposed;

    public RollingFileLogSink(RuntimeLogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Directory))
        {
            throw new ArgumentException("日志目录不能为空。", nameof(options));
        }

        if (options.MaxFileBytes <= 0 || options.MaxErrorFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "日志单文件上限必须大于 0。");
        }

        _options = options;
        Directory.CreateDirectory(options.Directory);
        _mainPath = Path.Combine(options.Directory, RuntimeLogOptions.MainFileName);
        _errorPath = Path.Combine(options.Directory, RuntimeLogOptions.ErrorFileName);
        _mainBytes = FileLength(_mainPath);
        _errorBytes = FileLength(_errorPath);

        PruneToBudgetLocked();
        _main = OpenAppend(_mainPath);
        _error = OpenAppend(_errorPath);
    }

    /// <summary>主日志路径（启动日志会打印给用户）。</summary>
    public string MainFilePath => _mainPath;

    /// <summary>错误专档路径。</summary>
    public string ErrorFilePath => _errorPath;

    public void Write(RuntimeLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var line = Format(entry);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetByteCount(line);
            if (_mainBytes > 0 && _mainBytes + bytes > _options.MaxFileBytes)
            {
                RotateMainLocked();
            }

            AppendLocked(ref _main, _mainPath, line, ref _mainBytes);

            // 关键错误优先进错误专档：即使主日志已被后续记录滚动掉，失败原因与堆栈仍可取证。
            if (entry.Level >= LogLevel.Warn)
            {
                if (_errorBytes > 0 && _errorBytes + bytes > _options.MaxErrorFileBytes)
                {
                    RotateErrorLocked();
                }

                AppendLocked(ref _error, _errorPath, line, ref _errorBytes);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseLocked(ref _main);
            CloseLocked(ref _error);
        }
    }

    private void AppendLocked(ref FileStream? stream, string path, string line, ref long bytes)
    {
        stream ??= OpenAppend(path);
        var payload = Encoding.UTF8.GetBytes(line);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
        bytes += payload.Length;
    }

    private void RotateMainLocked()
    {
        CloseLocked(ref _main);
        RotateArchivesLocked(_mainPath, _options.MaxArchivedFiles);
        _mainBytes = 0;
        _main = OpenAppend(_mainPath);
        PruneToBudgetLocked();
    }

    private void RotateErrorLocked()
    {
        CloseLocked(ref _error);
        RotateArchivesLocked(_errorPath, _options.MaxArchivedErrorFiles);
        _errorBytes = 0;
        _error = OpenAppend(_errorPath);
        PruneToBudgetLocked();
    }

    /// <summary>current → .1 → .2 …；最旧归档在移位前删除，保证归档份数固定。</summary>
    private void RotateArchivesLocked(string currentPath, int maxArchives)
    {
        var fileName = Path.GetFileName(currentPath);
        if (maxArchives <= 0)
        {
            TryDelete(currentPath);
            return;
        }

        TryDelete(RuntimeLogOptions.ArchivePath(_options.Directory, fileName, maxArchives));

        for (var index = maxArchives - 1; index >= 1; index--)
        {
            var source = RuntimeLogOptions.ArchivePath(_options.Directory, fileName, index);
            if (!File.Exists(source))
            {
                continue;
            }

            var destination = RuntimeLogOptions.ArchivePath(_options.Directory, fileName, index + 1);
            try
            {
                File.Move(source, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 归档挪不动时宁可覆盖旧归档，也不让写入失败。
                TryDelete(destination);
                TryDelete(source);
            }
        }

        if (!File.Exists(currentPath))
        {
            return;
        }

        try
        {
            File.Move(currentPath, RuntimeLogOptions.ArchivePath(_options.Directory, fileName, 1), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(currentPath);
        }
    }

    /// <summary>
    /// 总量预算（10MiB）兜底：单文件上限已经保证常态不超标，这里处理历史遗留或异常退出留下的较大文件，
    /// 从最旧归档开始删，当前正在写的两份文件不删。
    /// </summary>
    private void PruneToBudgetLocked()
    {
        var candidates = new List<(string Path, long Length, DateTime LastWrite)>();
        var total = 0L;

        foreach (var fileName in EnumerateKnownFileNames())
        {
            var path = Path.Combine(_options.Directory, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                total += info.Length;
                candidates.Add((path, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 读不到大小就不参与预算计算，也不删除。
            }
        }

        if (total <= _options.TotalBudgetBytes)
        {
            return;
        }

        foreach (var candidate in candidates
                     .Where(candidate => !IsActiveFile(candidate.Path))
                     .OrderBy(candidate => candidate.LastWrite))
        {
            if (total <= _options.TotalBudgetBytes)
            {
                break;
            }

            var before = File.Exists(candidate.Path) ? FileLength(candidate.Path) : 0;
            if (TryDelete(candidate.Path))
            {
                total -= before;
            }
        }
    }

    private bool IsActiveFile(string path) =>
        string.Equals(path, _mainPath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, _errorPath, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> EnumerateKnownFileNames()
    {
        var mainName = Path.GetFileName(_mainPath);
        var errorName = Path.GetFileName(_errorPath);
        yield return mainName;
        yield return errorName;

        for (var index = 1; index <= _options.MaxArchivedFiles; index++)
        {
            yield return RuntimeLogOptions.ArchiveName(mainName, index);
        }

        for (var index = 1; index <= _options.MaxArchivedErrorFiles; index++)
        {
            yield return RuntimeLogOptions.ArchiveName(errorName, index);
        }
    }

    private static string Format(RuntimeLogEntry entry)
    {
        var builder = new StringBuilder(160);
        builder.Append(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        builder.Append(" [").Append(entry.Level.ToTag()).Append(']');
        builder.Append(" [").Append(entry.Area.ToTag()).Append("] ");
        builder.Append(entry.Message).AppendLine();

        if (!string.IsNullOrEmpty(entry.ExceptionText))
        {
            foreach (var line in entry.ExceptionText.Split('\n'))
            {
                builder.Append("    ").Append(line.TrimEnd('\r')).AppendLine();
            }
        }

        return builder.ToString();
    }

    private static FileStream OpenAppend(string path) => new(
        path,
        FileMode.Append,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.SequentialScan);

    private static void CloseLocked(ref FileStream? stream)
    {
        stream?.Dispose();
        stream = null;
    }

    private static long FileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
