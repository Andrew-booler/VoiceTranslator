using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow { DataContext = new MainWindowViewModel(Program.Configuration) };
            desktop.Exit += (_, _) => RuntimeLog.Info(LogArea.Shutdown, "桌面生命周期退出事件（开始释放与收尾）。");
            RuntimeLog.Info(LogArea.Startup, "主窗口与视图模型已创建，等待用户操作。");
        }

        base.OnFrameworkInitializationCompleted();
    }
}
