namespace VoiceTranslator.Core.Diagnostics;

/// <summary>
/// 运行日志级别（docs/开发规范.md §5）：Debug 及以下只在 debug 模式写盘，Info 记录关键链路，
/// Warn/Error 必须保证留存（队列满时直写、并复制到错误专档）。
/// </summary>
public enum LogLevel
{
    Trace,
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>日志归类，便于按链路检索（启动、采集、切句、管线、播放、设备、收尾）。</summary>
public enum LogArea
{
    Startup,
    Configuration,
    Capture,
    Segmentation,
    Pipeline,
    Playback,
    Device,
    Shutdown,
    Diagnostic,
    Logging,
}

public static class LogLevelExtensions
{
    /// <summary>固定宽度标签，便于对齐阅读。</summary>
    public static string ToTag(this LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO",
        LogLevel.Warn => "WARN",
        LogLevel.Error => "ERROR",
        _ => "INFO",
    };
}

public static class LogAreaExtensions
{
    public static string ToTag(this LogArea area) => area switch
    {
        LogArea.Startup => "Startup",
        LogArea.Configuration => "Config",
        LogArea.Capture => "Capture",
        LogArea.Segmentation => "Segment",
        LogArea.Pipeline => "Pipeline",
        LogArea.Playback => "Playback",
        LogArea.Device => "Device",
        LogArea.Shutdown => "Shutdown",
        LogArea.Diagnostic => "Diagnostic",
        LogArea.Logging => "Logging",
        _ => area.ToString(),
    };
}

/// <summary>
/// 一条待落盘的日志记录。消息与异常文本在入队前已完成脱敏与长度截断，
/// 落盘侧不再接触任何密钥来源（NFR-08）。
/// </summary>
/// <param name="Timestamp">本地时间（仅供人读；段耗时用会话单调时钟单独记录）。</param>
/// <param name="Level">级别。</param>
/// <param name="Area">链路归类。</param>
/// <param name="Message">已脱敏、已截断的单行消息。</param>
/// <param name="ExceptionText">已脱敏的完整异常文本（含堆栈）；非异常记录为 null。</param>
public sealed record RuntimeLogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    LogArea Area,
    string Message,
    string? ExceptionText = null);

/// <summary>
/// 日志落盘目标。生产实现为 <see cref="RollingFileLogSink"/>；
/// 单元测试可替换为内存或阻塞实现，验证写入热路径不被磁盘拖慢。
/// </summary>
public interface IRuntimeLogSink : IDisposable
{
    void Write(RuntimeLogEntry entry);
}

/// <summary>
/// 日志选项。滚动策略（总量 ≤ 10MB）在这里集中定义：
/// 主日志单文件 2MiB、保留 3 份归档（当前 + 3 = 8MiB）；错误专档单文件 1MiB、保留 1 份归档（2MiB）；
/// 总量预算 10MiB，启动与每次滚动按预算裁掉最旧归档，保证不超过上限。
/// </summary>
public sealed record RuntimeLogOptions
{
    public const string MainFileName = "runtime.log";
    public const string ErrorFileName = "errors.log";

    /// <summary>日志目录；由宿主解析（软件所在目录，不可写时回退用户目录）。</summary>
    public string Directory { get; init; } = string.Empty;

    /// <summary>最低写入级别；debug 模式取 Debug（Trace 默认不写，避免刷屏）。</summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Debug;

    /// <summary>主日志单文件上限：2MiB。</summary>
    public long MaxFileBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>主日志归档份数：3 份（runtime.1.log ～ runtime.3.log）。</summary>
    public int MaxArchivedFiles { get; init; } = 3;

    /// <summary>错误专档单文件上限：1MiB。</summary>
    public long MaxErrorFileBytes { get; init; } = 1024 * 1024;

    /// <summary>错误专档归档份数：1 份（errors.1.log）。</summary>
    public int MaxArchivedErrorFiles { get; init; } = 1;

    /// <summary>日志目录总预算：10MiB；裁撤时只删除本应用的归档文件，从最旧开始。</summary>
    public long TotalBudgetBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>异步写入队列容量。队列满时 Trace/Debug 丢弃并计数，Warn/Error 直写不丢。</summary>
    public int QueueCapacity { get; init; } = 4096;

    /// <summary>停止时等待队列落盘的上限；超时后放弃剩余记录，不阻塞进程退出。</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>需要从日志文本中抹掉的密钥原值（来自当前配置，仅内存持有）。</summary>
    public IReadOnlyCollection<string> Secrets { get; init; } = Array.Empty<string>();

    /// <summary>时间来源；测试可注入固定时钟。</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;

    /// <summary>归档文件名：runtime.log → runtime.1.log。</summary>
    public static string ArchivePath(string directory, string fileName, int index) =>
        Path.Combine(directory, ArchiveName(fileName, index));

    public static string ArchiveName(string fileName, int index) =>
        Path.GetFileNameWithoutExtension(fileName) + "." + index + Path.GetExtension(fileName);
}
