using System.Diagnostics;
using Avalonia;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;
using VoiceTranslator.Desktop.Diagnostics;

namespace VoiceTranslator.Desktop;

internal static class Program
{
    /// <summary>
    /// 进程级配置：首次访问时加载一次。覆盖顺序为用户配置 &gt; 环境变量 &gt; 仓库 appsettings.json &gt; 内置默认。
    /// M0 阶段不做热更新，配置变更需重启进程（FR-603 的「下次会话生效」）。
    /// </summary>
    internal static ConfigurationLoadResult Configuration { get; } = ConfigurationLoader.Load();

    [STAThread]
    public static int Main(string[] args)
    {
        // --debug / --no-debug 是本进程的全局开关，不属于任何诊断子命令的参数；
        // 必须剔除，否则 --verify-e2e 会把它当成 WAV 路径。
        var runtimeArgs = args.Where(argument => !DebugModeResolver.IsSwitch(argument)).ToArray();

        // 程序是 GUI 子系统（WinExe，双击不弹黑框）：带参数启动时把输出接回调用方终端，
        // 没有终端可写就落日志文件。必须在任何输出之前完成，且不影响下面的返回值。
        var outputFallback = ConsoleBridge.Bind(runtimeArgs.Length > 0, args);

        RuntimeLogSetup.TryStart(Configuration, args);
        InstallCrashHandlers();

        if (outputFallback is not null)
        {
            RuntimeLog.Info(LogArea.Diagnostic, $"没有可附加的终端，诊断输出已改写到 {outputFallback}");
        }

        try
        {
            if (runtimeArgs.Length > 0)
            {
                return RunDiagnostics(runtimeArgs);
            }

            RuntimeLog.Info(LogArea.Startup, "启动界面（Avalonia classic desktop lifetime）。");
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(runtimeArgs);
            RuntimeLog.Info(LogArea.Shutdown, "界面生命周期结束，进程正常退出。");
            return 0;
        }
        catch (Exception ex)
        {
            RuntimeLog.Error(LogArea.Startup, "未处理异常导致进程退出。", ex);
            throw;
        }
        finally
        {
            // 把异步队列里剩余记录落盘；未启用日志时是空操作。
            RuntimeLog.Shutdown();
        }
    }

    private static int RunDiagnostics(string[] args)
    {
        RuntimeLog.Info(LogArea.Diagnostic, $"诊断入口开始：{string.Join(' ', args)}");
        var startedAt = Stopwatch.GetTimestamp();
        var exitCode = DiagnosticsCommand.Run(args, Configuration);
        RuntimeLog.Info(
            LogArea.Diagnostic,
            $"诊断入口结束：{args[0]}，退出码 {exitCode}，耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0}ms");
        return exitCode;
    }

    /// <summary>
    /// 崩溃取证（FR-701）：只记录、不改变进程行为；debug 模式关闭时这些回调是空操作。
    /// </summary>
    private static void InstallCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            RuntimeLog.Error(
                LogArea.Startup,
                "AppDomain 未处理异常（进程即将终止）。",
                eventArgs.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            RuntimeLog.Error(LogArea.Startup, "未被观察的任务异常。", eventArgs.Exception);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
