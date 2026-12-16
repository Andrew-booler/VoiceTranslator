using Avalonia;
using VoiceTranslator.Core.Configuration;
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
        if (args.Length > 0)
        {
            return DiagnosticsCommand.Run(args, Configuration);
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
