using System.Runtime.InteropServices;
using System.Text;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 控制台桥接：程序按 GUI 子系统（WinExe）构建，双击启动不再弹出控制台黑框；
/// 带参数启动（诊断入口）时把标准输出接回调用方终端，另开新窗口之外没有终端可写时改为落日志文件。
/// 只改输出流，不改变 <c>Main</c> 的返回值，因此各诊断入口的退出码语义不变。
/// </summary>
internal static class ConsoleBridge
{
    private const int AttachParentProcess = -1;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;

    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int stdHandle);

    /// <param name="cliMode">是否带诊断参数启动；无参数即正常界面启动，此时完全不碰控制台。</param>
    /// <param name="args">原始命令行，只用于回退日志的文件头。</param>
    /// <returns>回退到文件时返回该文件路径；接回控制台或界面模式返回 null。</returns>
    public static string? Bind(bool cliMode, IReadOnlyList<string> args)
    {
        if (!cliMode)
        {
            return null;
        }

        // 先附加到调用方控制台：交互式终端里输出才会落回用户当前窗口。
        // 被重定向到管道/文件时标准句柄本来就有效，附加失败也不影响后续写入。
        TryAttachParentConsole();

        if (!HasUsableStdHandle(StdOutputHandle))
        {
            return RedirectToFile(args);
        }

        try
        {
            // AutoFlush：进程退出前不把输出留在缓冲里。
            var encoding = OutputEncoding();
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), encoding) { AutoFlush = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return RedirectToFile(args);
        }

        return null;
    }

    private static void TryAttachParentConsole()
    {
        try
        {
            AttachConsole(AttachParentProcess);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 非 Windows 或无该入口：标准句柄检查与文件回退仍照常工作。
        }
    }

    private static bool HasUsableStdHandle(int which)
    {
        var handle = GetStdHandle(which);
        return handle != IntPtr.Zero && handle != InvalidHandle;
    }

    private static Encoding OutputEncoding()
    {
        try
        {
            return Console.OutputEncoding;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>没有可用的标准输出：把 Console 输出改写进日志文件，避免诊断结果静默丢失。</summary>
    private static string? RedirectToFile(IReadOnlyList<string> args)
    {
        var path = CreateLogPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var writer = new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("# VoiceTranslator 命令行输出（没有可附加的终端，已改写到此文件）");
            writer.WriteLine($"# 启动时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            writer.WriteLine($"# 命令行：VoiceTranslator.exe {string.Join(' ', args)}");
            writer.WriteLine();
            Console.SetOut(writer);
            Console.SetError(writer);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 连日志文件都写不了：保持原样退出，不因输出重定向失败改变退出码与行为。
            return null;
        }
    }

    /// <summary>与运行日志同目录（软件目录 logs\，不可写时回退 %LOCALAPPDATA%），文件名带启动时刻。</summary>
    private static string CreateLogPath()
    {
        var (directory, _) = LogDirectoryResolver.Resolve(
            AppContext.BaseDirectory,
            LogDirectoryResolver.DefaultFallbackDirectory);
        var root = directory ?? Path.GetTempPath();
        return Path.Combine(root, $"cli-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    }
}
