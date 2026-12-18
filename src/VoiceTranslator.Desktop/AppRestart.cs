using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 自动重启（设置窗口里「日志开关变更 → 现在重启」）：用与本次启动相同的可执行文件与参数拉起新进程再退出当前进程。
/// 新进程的配置完全从用户配置文件重新加载，重启本身不写配置，因此不会覆盖刚保存的设置。
/// </summary>
internal static class AppRestart
{
    /// <summary>拉起新进程并在成功后退出当前程序；失败时返回原因（由调用方提示，不抛异常）。</summary>
    public static bool TryRestart(out string error)
    {
        error = string.Empty;

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            error = "取不到当前程序的可执行文件路径";
            return false;
        }

        var commandLine = Environment.GetCommandLineArgs();
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };

        // 由 dotnet 宿主启动时（dotnet xxx.dll），程序集路径是第一个参数，必须一并带上。
        if (commandLine.Length > 0
            && commandLine[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(commandLine[0]);
        }

        foreach (var argument in commandLine.Skip(1))
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            error = ex.Message;
            return false;
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }

        return true;
    }
}
