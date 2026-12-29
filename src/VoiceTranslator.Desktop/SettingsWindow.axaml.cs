using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 独立设置窗口：与主窗口共用同一个视图模型（<see cref="MainWindowViewModel"/>），
/// 因此「未保存的更改」提示、保存结果与主窗口一致；密钥输入框只显示圆点，已保存的密钥不回显（NFR-08）。
/// 由主窗口顶部「设置」按钮打开，同一时刻只保留一个实例。
/// 破坏性操作（恢复默认设置、删除已保存的密钥）与「日志开关需要重启」都在这里二次确认。
/// </summary>
public partial class SettingsWindow : Window
{
    private MainWindowViewModel? _viewModel;
    private bool _restartPromptOpen;

    public SettingsWindow() => AvaloniaXamlLoader.Load(this);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (DataContext is MainWindowViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            viewModel.RestartRequired += OnRestartRequired;
            // 每次打开都按「本次进程是否启用日志 + 目录是否存在」重算按钮与文案（FR-701）。
            viewModel.RefreshLogFolderState();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.RestartRequired -= OnRestartRequired;
            _viewModel = null;
        }

        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.ShowAdvancedSettings)
            && _viewModel is { ShowAdvancedSettings: true })
        {
            // 展开高级项后把视口滚到底部：新展开的内容在下方，不滚就会落在可视范围外，看起来像没反应。
            // 等布局把新内容量出来之后再滚（150ms 后 Extent 才是新高度）。
            DispatcherTimer.RunOnce(
                () =>
                {
                    if (this.FindControl<ScrollViewer>("SettingsScrollViewer") is { } scroll)
                    {
                        scroll.Offset = new Vector(scroll.Offset.X, scroll.Extent.Height);
                    }
                },
                TimeSpan.FromMilliseconds(150));
        }
    }

    /// <summary>恢复默认设置：二次确认，明确说明会重置什么、密钥不受影响。</summary>
    private async void ResetDefaults_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        var confirmed = await ShowConfirmAsync(
            "恢复默认设置",
            "会把界面上的设置与用户配置里的对应项恢复为默认值（音源、字幕、音量、播报、断句、回声、日志开关等）。",
            "已保存的三处 API 密钥保持不变，配置文件里界面没有暴露的其它键也不会被删除。",
            "恢复默认设置",
            "取消");

        if (confirmed)
        {
            viewModel.ResetSettingsToDefaults();
        }
    }

    /// <summary>删除已保存的密钥：二次确认，明确提示删除后果与当前不可用。</summary>
    private async void DeleteApiKeys_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        var confirmed = await ShowConfirmAsync(
            "删除已保存的 API 密钥",
            "会删除用户配置里保存的三处 API 密钥（识别、翻译、合成），删除后需要重新填写并保存才能开始会话。",
            "其它设置保持不变；用环境变量（VT_ASR_API_KEY 等）提供的密钥不在配置文件里，不受影响。",
            "删除密钥",
            "取消");

        if (confirmed)
        {
            viewModel.DeleteSavedApiKeys();
        }
    }

    private void OnRestartRequired()
    {
        // 事件在保存命令里同步触发：改成异步弹框，避免在命令执行中重入。
        Dispatcher.UIThread.Post(() => _ = PromptRestartAsync());
    }

    /// <summary>
    /// 日志开关改动后询问是否立即重启：选「稍后」只保留「下次启动生效」的提示，不做任何重启动作。
    /// 会话运行中先提示会停止会话，确认后才停止并重启。
    /// </summary>
    private async Task PromptRestartAsync()
    {
        if (_viewModel is not { } viewModel || _restartPromptOpen)
        {
            return;
        }

        _restartPromptOpen = true;
        try
        {
            var restart = await ShowConfirmAsync(
                "需要重启程序",
                "日志开关的改动已保存，需要重启程序才能生效。现在重启吗？",
                "点「稍后」只保存设置，下次启动程序时生效；重启会保留当前的启动参数。",
                "现在重启",
                "稍后");

            if (!restart)
            {
                return;
            }

            if (viewModel.IsRunning)
            {
                var stopAndRestart = await ShowConfirmAsync(
                    "会话正在运行",
                    "重启会先停止当前会话（与点「停止会话」的收尾一致），本次字幕到此结束。",
                    "点「跳过」可以留在界面里，稍后手动重启。",
                    "停止并重启",
                    "跳过");

                if (!stopAndRestart)
                {
                    return;
                }

                await viewModel.StopBeforeRestartAsync();
            }

            if (!AppRestart.TryRestart(out var error))
            {
                viewModel.ReportRestartFailure(error);
            }
        }
        finally
        {
            _restartPromptOpen = false;
        }
    }

    /// <summary>通用确认框（与主窗口退出确认同一写法）：返回 true 表示点了确认按钮。</summary>
    private async Task<bool> ShowConfirmAsync(
        string title,
        string message,
        string detail,
        string confirmText,
        string cancelText)
    {
        var confirmed = false;
        var dialog = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#FF1E1E1E")),
        };

        var confirmButton = new Button
        {
            Content = confirmText,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        confirmButton.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };

        var cancelButton = new Button
        {
            Content = cancelText,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        cancelButton.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14,
                    Foreground = Brushes.White,
                },
                new TextBlock
                {
                    Text = detail,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.Parse("#FFB8B8B8")),
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10,
                    Children = { cancelButton, confirmButton },
                },
            },
        };

        await dialog.ShowDialog(this).ConfigureAwait(true);
        return confirmed;
    }
}
