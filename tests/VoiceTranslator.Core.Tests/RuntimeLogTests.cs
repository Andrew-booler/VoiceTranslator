using System.Diagnostics;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Core.Tests;

public sealed class DebugModeResolverTests
{
    [Fact]
    public void Command_Line_Enable_Overrides_Configuration_And_Environment()
    {
        var setting = DebugModeResolver.Resolve(false, new[] { "--debug" }, _ => "0");

        Assert.True(setting.Enabled);
        Assert.Equal(DebugModeSource.CommandLine, setting.Source);
        Assert.Contains("--debug", setting.ToDisplayName(), StringComparison.Ordinal);
    }

    [Fact]
    public void Command_Line_Disable_Overrides_Environment_Enable()
    {
        var setting = DebugModeResolver.Resolve(true, new[] { "--no-debug" }, _ => "1");

        Assert.False(setting.Enabled);
        Assert.Equal(DebugModeSource.CommandLine, setting.Source);
    }

    [Fact]
    public void Last_Command_Line_Switch_Wins()
    {
        var setting = DebugModeResolver.Resolve(false, new[] { "--debug", "--no-debug" }, _ => null);

        Assert.False(setting.Enabled);
        Assert.Equal(DebugModeSource.CommandLine, setting.Source);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("On", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("off", false)]
    public void Environment_Overrides_Configuration(string value, bool expected)
    {
        var setting = DebugModeResolver.Resolve(!expected, Array.Empty<string>(), _ => value);

        Assert.Equal(expected, setting.Enabled);
        Assert.Equal(DebugModeSource.EnvironmentVariable, setting.Source);
    }

    [Fact]
    public void Unknown_Environment_Value_Falls_Back_To_Configuration()
    {
        var setting = DebugModeResolver.Resolve(true, Array.Empty<string>(), _ => "maybe");

        Assert.True(setting.Enabled);
        Assert.Equal(DebugModeSource.Configuration, setting.Source);
    }

    [Fact]
    public void Switch_Predicate_Matches_Both_Directions()
    {
        Assert.True(DebugModeResolver.IsSwitch("--debug"));
        Assert.True(DebugModeResolver.IsSwitch("--NO-DEBUG"));
        Assert.False(DebugModeResolver.IsSwitch("--verify-session"));
    }
}

public sealed class LogDirectoryResolverTests
{
    [Fact]
    public void Prefers_Software_Directory_When_Writable()
    {
        var (directory, fellBack) = LogDirectoryResolver.Resolve(
            @"C:\app",
            @"C:\fallback",
            _ => true);

        Assert.Equal(Path.Combine(@"C:\app", LogDirectoryResolver.FolderName), directory);
        Assert.False(fellBack);
    }

    [Fact]
    public void Falls_Back_To_User_Directory_When_Software_Directory_Is_Read_Only()
    {
        var (directory, fellBack) = LogDirectoryResolver.Resolve(
            @"C:\Program Files\VoiceTranslator",
            @"C:\Users\user\AppData\Local\VoiceTranslator\logs",
            path => !path.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(@"C:\Users\user\AppData\Local\VoiceTranslator\logs", directory);
        Assert.True(fellBack);
    }

    [Fact]
    public void Returns_Null_When_Neither_Directory_Is_Writable()
    {
        var (directory, fellBack) = LogDirectoryResolver.Resolve(@"C:\app", @"C:\fallback", _ => false);

        Assert.Null(directory);
        Assert.True(fellBack);
    }

    [Fact]
    public void FindExistingDirectory_Returns_Existing_Software_Directory_Without_Touching_Fallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "vt-logdir-" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, LogDirectoryResolver.FolderName);
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(primary);
        try
        {
            Assert.Equal(primary, LogDirectoryResolver.FindExistingDirectory(root, fallback));
            Assert.False(Directory.Exists(fallback)); // 只读查找：不探测写、不建回退目录
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindExistingDirectory_Does_Not_Create_Directory_When_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "vt-logdir-" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, LogDirectoryResolver.FolderName);
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(root);
        try
        {
            Assert.Null(LogDirectoryResolver.FindExistingDirectory(root, fallback));
            Assert.False(Directory.Exists(primary));
            Assert.False(Directory.Exists(fallback));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindExistingDirectory_Falls_Back_To_Existing_Fallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "vt-logdir-" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, LogDirectoryResolver.FolderName);
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(fallback);
        try
        {
            Assert.Equal(fallback, LogDirectoryResolver.FindExistingDirectory(root, fallback));
            Assert.False(Directory.Exists(primary));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindExistingDirectory_Prefers_Primary_When_Both_Exist()
    {
        var root = Path.Combine(Path.GetTempPath(), "vt-logdir-" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, LogDirectoryResolver.FolderName);
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(fallback);
        try
        {
            Assert.Equal(primary, LogDirectoryResolver.FindExistingDirectory(root, fallback));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, @"C:\fallback")]
    [InlineData("", @"C:\fallback")]
    [InlineData("  ", @"C:\fallback")]
    [InlineData(@"C:\app", null)]
    [InlineData(@"C:\app", "  ")]
    public void FindExistingDirectory_Validates_Arguments(string? baseDirectory, string? fallbackDirectory)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => LogDirectoryResolver.FindExistingDirectory(baseDirectory!, fallbackDirectory!));
    }

    [Fact]
    public void FindExistingDirectory_Agrees_With_Resolve_When_Directory_Is_Writable()
    {
        var root = Path.Combine(Path.GetTempPath(), "vt-logdir-" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, LogDirectoryResolver.FolderName);
        var fallback = Path.Combine(root, "fallback");
        Directory.CreateDirectory(primary);
        try
        {
            var (resolved, fellBack) = LogDirectoryResolver.Resolve(root, fallback, _ => true);
            var existing = LogDirectoryResolver.FindExistingDirectory(root, fallback);

            Assert.False(fellBack);
            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(resolved!), Path.GetFullPath(existing!));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

public sealed class RollingFileLogSinkTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "vt-log-tests-" + Guid.NewGuid().ToString("N"));

    public RollingFileLogSinkTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private RuntimeLogOptions SmallOptions() => new()
    {
        Directory = _directory,
        MaxFileBytes = 1024,
        MaxArchivedFiles = 2,
        MaxErrorFileBytes = 1024,
        MaxArchivedErrorFiles = 1,
        TotalBudgetBytes = 4096,
        Clock = () => DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void Rotation_Keeps_Total_Size_Within_Budget()
    {
        var options = SmallOptions();

        using (var sink = new RollingFileLogSink(options))
        {
            for (var index = 0; index < 500; index++)
            {
                sink.Write(new RuntimeLogEntry(
                    DateTimeOffset.UnixEpoch,
                    LogLevel.Info,
                    LogArea.Startup,
                    new string('x', 120) + index));
            }
        }

        var files = Directory.GetFiles(_directory);
        var total = files.Sum(path => new FileInfo(path).Length);

        Assert.True(total <= options.TotalBudgetBytes, $"日志总量 {total} 字节超过预算 {options.TotalBudgetBytes}。");
        Assert.Contains(files, path => Path.GetFileName(path) == "runtime.log");
        Assert.Contains(files, path => Path.GetFileName(path) == "runtime.1.log");
        Assert.Contains(files, path => Path.GetFileName(path) == "runtime.2.log");
        Assert.DoesNotContain(files, path => Path.GetFileName(path) == "runtime.3.log");
    }

    [Fact]
    public void Error_Journal_Survives_Main_Log_Rotation()
    {
        var options = SmallOptions() with { MaxErrorFileBytes = 4096, MaxArchivedErrorFiles = 1 };

        using (var sink = new RollingFileLogSink(options))
        {
            sink.Write(new RuntimeLogEntry(
                DateTimeOffset.UnixEpoch,
                LogLevel.Error,
                LogArea.Pipeline,
                "段 s-000001 识别失败：密钥配额不足",
                "ProviderException: quota exceeded"));

            for (var index = 0; index < 500; index++)
            {
                sink.Write(new RuntimeLogEntry(
                    DateTimeOffset.UnixEpoch,
                    LogLevel.Info,
                    LogArea.Capture,
                    new string('y', 120) + index));
            }
        }

        var errorFiles = Directory.GetFiles(_directory, "errors*.log");
        var errorText = string.Join("\n", errorFiles.Select(File.ReadAllText));

        Assert.Contains("识别失败", errorText, StringComparison.Ordinal);
        Assert.Contains("ProviderException", errorText, StringComparison.Ordinal);
    }
}

public sealed class RuntimeLoggerTests
{
    [Fact]
    public void Write_Does_Not_Block_When_Queue_Is_Full()
    {
        using var gate = new ManualResetEventSlim(false);
        using var sink = new BlockingOnDebugSink(gate);
        var logger = new RuntimeLogger(
            new RuntimeLogOptions
            {
                Directory = "unused",
                QueueCapacity = 2,
                MinimumLevel = LogLevel.Debug,
                ShutdownTimeout = TimeSpan.FromMilliseconds(200),
            },
            sink);

        // 先让写线程进入磁盘写入并卡住，模拟慢磁盘；之后所有写入都必须立即返回。
        logger.Write(LogLevel.Debug, LogArea.Capture, "触发写线程");
        Assert.True(sink.Blocked.Wait(TimeSpan.FromSeconds(2)), "写线程没有按预期进入写入等待。");

        var stopwatch = Stopwatch.StartNew();
        for (var index = 0; index < 500; index++)
        {
            logger.Write(LogLevel.Debug, LogArea.Capture, "热路径记录 " + index);
        }

        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"写日志耗时 {stopwatch.Elapsed}，热路径不应被磁盘拖住。");
        Assert.True(logger.DroppedCount > 0, "队列满后应统计被丢弃的低级别记录。");

        gate.Set();
        logger.Dispose();
    }

    [Fact]
    public void Warn_Is_Written_Even_When_Queue_Is_Full()
    {
        using var gate = new ManualResetEventSlim(false);
        using var sink = new BlockingOnDebugSink(gate);
        var logger = new RuntimeLogger(
            new RuntimeLogOptions
            {
                Directory = "unused",
                QueueCapacity = 1,
                MinimumLevel = LogLevel.Debug,
                ShutdownTimeout = TimeSpan.FromMilliseconds(200),
            },
            sink);

        logger.Write(LogLevel.Debug, LogArea.Capture, "先占住写线程");
        Assert.True(sink.Blocked.Wait(TimeSpan.FromSeconds(2)), "写线程没有按预期进入写入等待。");

        for (var index = 0; index < 20; index++)
        {
            logger.Write(LogLevel.Debug, LogArea.Capture, "占满队列 " + index);
        }

        Assert.True(logger.DroppedCount > 0, $"应先出现丢弃以证明队列已满，实际 dropped={logger.DroppedCount}。");

        logger.Write(LogLevel.Warn, LogArea.Capture, "设备重建失败，必须留痕");

        // 写线程被 Debug 记录卡住，Warn 只能来自「队列满时直写」这条兜底路径。
        Assert.Contains(
            sink.Entries,
            entry => entry.Level == LogLevel.Warn && entry.Message.Contains("设备重建失败", StringComparison.Ordinal));

        gate.Set();
        logger.Dispose();
    }

    [Fact]
    public void Secrets_And_Authorization_Headers_Are_Redacted()
    {
        var sink = new CollectingSink();
        var logger = new RuntimeLogger(
            new RuntimeLogOptions
            {
                Directory = "unused",
                Secrets = new[] { "secret-key-123456" },
                Clock = () => DateTimeOffset.UnixEpoch,
            },
            sink);

        logger.Write(
            LogLevel.Info,
            LogArea.Configuration,
            "apiKey=secret-key-123456；Authorization: Bearer abcdefgh12345678；原值 secret-key-123456");
        logger.Write(
            LogLevel.Error,
            LogArea.Pipeline,
            "翻译失败",
            new InvalidOperationException("请求头里带着 secret-key-123456"));
        logger.Dispose();

        Assert.NotEmpty(sink.Entries);
        var all = string.Join("\n", sink.Entries.Select(entry => entry.Message + "\n" + entry.ExceptionText));
        Assert.DoesNotContain("secret-key-123456", all, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefgh12345678", all, StringComparison.Ordinal);
        Assert.Contains("***", all, StringComparison.Ordinal);
    }

    private sealed class BlockingOnDebugSink : IRuntimeLogSink
    {
        private readonly ManualResetEventSlim _gate;
        private readonly object _sync = new();
        private readonly List<RuntimeLogEntry> _entries = new();

        public BlockingOnDebugSink(ManualResetEventSlim gate) => _gate = gate;

        /// <summary>写线程已经进入 Debug 记录的写盘等待（此后队列必然开始堆积）。</summary>
        public ManualResetEventSlim Blocked { get; } = new(false);

        public IReadOnlyList<RuntimeLogEntry> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToArray();
                }
            }
        }

        public void Write(RuntimeLogEntry entry)
        {
            if (entry.Level == LogLevel.Debug)
            {
                Blocked.Set();
                _gate.Wait(TimeSpan.FromSeconds(5));
            }

            lock (_sync)
            {
                _entries.Add(entry);
            }
        }

        public void Dispose() => Blocked.Dispose();
    }

    private sealed class CollectingSink : IRuntimeLogSink
    {
        private readonly object _sync = new();
        private readonly List<RuntimeLogEntry> _entries = new();

        public IReadOnlyList<RuntimeLogEntry> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToArray();
                }
            }
        }

        public void Write(RuntimeLogEntry entry)
        {
            lock (_sync)
            {
                _entries.Add(entry);
            }
        }

        public void Dispose()
        {
        }
    }
}

public sealed class ConfigurationLogTextTests
{
    [Fact]
    public void Describe_Never_Contains_Api_Key_Values()
    {
        var configuration = new AppConfiguration
        {
            Providers = new ProvidersConfiguration
            {
                Asr = new AsrConfiguration { ApiKey = "asr-secret-value", ApiKeySource = ApiKeySource.UserFile },
                Mt = new MtConfiguration { ApiKey = "mt-secret-value", ApiKeySource = ApiKeySource.EnvironmentVariable },
                Tts = new TtsConfiguration { ApiKey = "tts-secret-value", ApiKeySource = ApiKeySource.BaseFile },
            },
        };

        var text = string.Join("\n", ConfigurationLogText.Describe(configuration));

        Assert.DoesNotContain("asr-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("mt-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tts-secret-value", text, StringComparison.Ordinal);
        Assert.Contains("用户配置", text, StringComparison.Ordinal);
        Assert.Contains("环境变量", text, StringComparison.Ordinal);
        Assert.Contains("仓库配置", text, StringComparison.Ordinal);
    }
}
