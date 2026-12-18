using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace VoiceTranslator.Desktop;

public partial class MainWindow : Window
{
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkS = 0x53;
    private const int VkM = 0x4D;
    private const int VkH = 0x48;

    private TrayIcon? _trayIcon;
    private NativeMenuItem? _showItem;
    private NativeMenuItem? _startItem;
    private NativeMenuItem? _stopItem;
    private NativeMenuItem? _muteItem;
    private NativeMenuItem? _subtitleItem;
    private SubtitleWindow? _subtitleWindow;

    /// <summary>独立设置窗口：点顶部「设置」打开，同一时刻只保留一个实例。</summary>
    private SettingsWindow? _settingsWindow;
    private DispatcherTimer? _hotkeyTimer;
    private MainWindowViewModel? _viewModel;
    private bool _sessionKeyDown;
    private bool _muteKeyDown;
    private bool _windowKeyDown;

    /// <summary>托盘菜单「退出」是明确要退出，此时不再拦截关闭。</summary>
    private bool _allowClose;

    /// <summary>上次因会话在运行而拦下关闭的时刻；30 秒内再关闭一次即强制退出。</summary>
    private DateTimeOffset? _closeBlockedAt;

    /// <summary>确认框已打开时不再重复弹（避免连点关闭叠出多个对话框）。</summary>
    private bool _exitDialogOpen;

    public MainWindow() => AvaloniaXamlLoader.Load(this);

    /// <summary>
    /// 关闭即退出：会话运行时先把关闭拦下并**立即弹出确认框**（不再依赖告警区，用户不会以为死机），
    /// 确认框里写明「30 秒内再次关闭可强制退出」；确认后退，取消则留在界面。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_allowClose || _viewModel is not { IsRunning: true })
        {
            base.OnClosing(e);
            return;
        }

        var now = DateTimeOffset.Now;
        if (_closeBlockedAt is { } blocked && (now - blocked).TotalSeconds < 30)
        {
            // 已经提示过，用户在 30 秒内再次关闭：按提示强制退出。
            _allowClose = true;
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        _closeBlockedAt = now;
        _ = ConfirmExitWhileRunningAsync();
    }

    /// <summary>会话运行中的退出确认：两个按钮，取消留在界面；确认后不再拦截。</summary>
    private async Task ConfirmExitWhileRunningAsync()
    {
        if (_exitDialogOpen)
        {
            return;
        }

        _exitDialogOpen = true;
        try
        {
            var confirmed = false;
            var dialog = new Window
            {
                Title = "退出确认",
                Width = 460,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.Parse("#FF1E1E1E")),
            };

            var confirmButton = new Button
            {
                Content = "仍然退出",
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            confirmButton.Click += (_, _) =>
            {
                confirmed = true;
                dialog.Close();
            };

            var cancelButton = new Button
            {
                Content = "取消关闭（继续运行）",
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
                        Text = "会话正在运行，关闭窗口会直接退出程序，本次内容可能丢失。",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 14,
                        Foreground = Brushes.White,
                    },
                    new TextBlock
                    {
                        Text = "建议先点「停止会话」再关闭。若必须立刻退出，点「仍然退出」，"
                             + "或 30 秒内再关闭一次窗口即可强制退出；点「取消关闭」则继续运行。",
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
            if (confirmed)
            {
                _allowClose = true;
                Close();
            }
        }
        finally
        {
            _exitDialogOpen = false;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        _viewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Screens.Changed += OnScreensChanged;
        CreateTrayIcon(viewModel);
        StartHotkeyPolling(viewModel);
        SyncTray(viewModel);
    }

    protected override void OnClosed(EventArgs e)
    {
        Screens.Changed -= OnScreensChanged;

        if (_hotkeyTimer is not null)
        {
            _hotkeyTimer.Stop();
            _hotkeyTimer = null;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }

        _subtitleWindow?.Close();
        _subtitleWindow = null;

        _settingsWindow?.Close();
        _settingsWindow = null;

        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        base.OnClosed(e);
    }

    /// <summary>导出最近一次会话记录（FR-506）：系统保存对话框选目标，VM 负责复制与错误提示。</summary>
    private async void ExportRecord_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || viewModel.LastRecordPath is not { } source)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出会话记录",
            SuggestedFileName = System.IO.Path.GetFileName(source),
            DefaultExtension = "tsv",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("TSV 文本")
                {
                    Patterns = new[] { "*.tsv" },
                    MimeTypes = new[] { "text/tab-separated-values" },
                },
            },
        });

        if (file?.TryGetLocalPath() is { } destination)
        {
            viewModel.ExportRecordTo(destination);
        }
    }

    private void ToggleSubtitleWindow_Click(object? sender, RoutedEventArgs e) => ToggleSubtitleWindow();

    /// <summary>打开独立设置窗口（密钥、音源、字幕、播报等），已打开时直接切到前台。</summary>
    private void OpenSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow { DataContext = viewModel };
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show(this);
        }
        else
        {
            _settingsWindow.Activate();
        }
    }

    /// <summary>托盘（FR-503）：显示主窗口、开始/停止、静音、字幕浮窗与退出；图标缺失时不影响主界面。</summary>
    private void CreateTrayIcon(MainWindowViewModel viewModel)
    {
        WindowIcon? icon;
        try
        {
            icon = new WindowIcon(AssetLoader.Open(new Uri("avares://VoiceTranslator.Desktop/Assets/tray.ico")));
        }
        catch (Exception)
        {
            // 图标缺失时跳过托盘，避免整个窗口启动失败。
            return;
        }

        var menu = new NativeMenu();

        _showItem = new NativeMenuItem("隐藏主窗口（Ctrl+Alt+H）");
        _showItem.Click += (_, _) => ToggleMainWindowVisibility();
        menu.Add(_showItem);

        _startItem = new NativeMenuItem("开始会话（Ctrl+Alt+S）");
        _startItem.Click += async (_, _) => await viewModel.StartAsync();
        menu.Add(_startItem);

        _stopItem = new NativeMenuItem("停止会话（Ctrl+Alt+S）");
        _stopItem.Click += async (_, _) => await viewModel.StopAsync();
        menu.Add(_stopItem);

        _muteItem = new NativeMenuItem("静音译文（Ctrl+Alt+M）");
        _muteItem.Click += (_, _) => viewModel.ToggleMute();
        menu.Add(_muteItem);

        _subtitleItem = new NativeMenuItem("显示字幕浮窗");
        _subtitleItem.Click += (_, _) => ToggleSubtitleWindow();
        menu.Add(_subtitleItem);

        menu.Add(new NativeMenuItemSeparator());
        var exit = new NativeMenuItem("退出");
        exit.Click += (_, _) =>
        {
            // 托盘里明确点「退出」= 真的要退出，不再走「会话运行中先拦一次」。
            _allowClose = true;
            Close();
        };
        menu.Add(exit);

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "VoiceTranslator",
            Menu = menu,
            IsVisible = true,
        };
        _trayIcon.Clicked += (_, _) => ToggleMainWindowVisibility();
    }

    private void SyncTray(MainWindowViewModel viewModel)
    {
        if (_showItem is not null)
        {
            _showItem.Header = IsVisible ? "隐藏主窗口（Ctrl+Alt+H）" : "显示主窗口（Ctrl+Alt+H）";
        }

        if (_startItem is not null)
        {
            _startItem.IsEnabled = !viewModel.IsRunning;
        }

        if (_stopItem is not null)
        {
            _stopItem.IsEnabled = viewModel.IsRunning;
        }

        if (_muteItem is not null)
        {
            // 与主界面按钮同源：播报关闭时托盘项也置灰，标题直接写明原因。
            _muteItem.IsEnabled = viewModel.CanToggleMute;
            _muteItem.Header = viewModel.CanToggleMute
                ? viewModel.Mute ? "取消静音译文（Ctrl+Alt+M）" : "静音译文（Ctrl+Alt+M）"
                : "静音译文（未开启播报）";
        }

        if (_subtitleItem is not null)
        {
            _subtitleItem.Header = _subtitleWindow?.IsVisible == true ? "隐藏字幕浮窗" : "显示字幕浮窗";
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsRunning)
            or nameof(MainWindowViewModel.Mute)
            or nameof(MainWindowViewModel.SpeakOutput))
        {
            SyncTray(viewModel);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.SubtitleText))
        {
            // 加固：曾有反馈「浮窗里文本已有但屏幕不重绘」，字幕变化时主动请求一次重绘。
            _subtitleWindow?.InvalidateVisual();
        }
    }

    private void ToggleMainWindowVisibility()
    {
        if (IsVisible)
        {
            Hide();
        }
        else
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        if (_viewModel is { } viewModel)
        {
            SyncTray(viewModel);
        }
    }

    private void ToggleSubtitleWindow()
    {
        if (_subtitleWindow is null)
        {
            if (DataContext is not MainWindowViewModel viewModel)
            {
                return;
            }

            _subtitleWindow = new SubtitleWindow { DataContext = viewModel };

            // 加固：曾有反馈「浮窗里文本已有但屏幕不重绘」，这里在字幕变化时主动请求一次重绘。
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subtitleWindow.Closed += (_, _) =>
            {
                viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _subtitleWindow = null;
                if (_viewModel is { } current)
                {
                    SyncTray(current);
                }
            };
        }

        if (_subtitleWindow.IsVisible)
        {
            _subtitleWindow.Hide();
        }
        else
        {
            _subtitleWindow.Show();
            PositionSubtitleWindow();
            _subtitleWindow.Activate();
        }

        if (_viewModel is { } viewModel2)
        {
            SyncTray(viewModel2);
        }
    }

    /// <summary>
    /// 浮窗定位（M4 高 DPI / 多显示器）：优先放在主窗口所在屏幕，取不到时退回主屏；
    /// 用该屏的 WorkingArea（物理像素）与 Scaling 换算逻辑尺寸，并夹在有效工作区内，
    /// 避免显示器缩放不同或工作区偏移时窗口跑到屏幕外。屏幕参数变化时由 Screens.Changed 重新定位。
    /// </summary>
    private void PositionSubtitleWindow()
    {
        if (_subtitleWindow is null)
        {
            return;
        }

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var width = (int)Math.Ceiling(_subtitleWindow.Width * screen.Scaling);
        var height = (int)Math.Ceiling(_subtitleWindow.Height * screen.Scaling);

        var x = area.X + Math.Max(0, (area.Width - width) / 2);
        var y = area.Y + Math.Max(0, area.Height - height - 48);

        // 夹在屏幕工作区内：多显示器排列有负坐标或副屏较小时也不会跑到屏幕外。
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.X + area.Width - width));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Y + area.Height - height));

        _subtitleWindow.Position = new PixelPoint(x, y);
    }

    private void OnScreensChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(PositionSubtitleWindow);

    /// <summary>
    /// 全局热键（FR-503）：轮询 GetAsyncKeyState，不依赖窗口焦点。
    /// 默认组合：Ctrl+Alt+S 开始/停止、Ctrl+Alt+M 静音、Ctrl+Alt+H 显示/隐藏主窗口；
    /// 轮询方式不注册系统热键，无法检测与其他软件的冲突，仅在进程运行期间有效。
    /// </summary>
    private void StartHotkeyPolling(MainWindowViewModel viewModel)
    {
        _hotkeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hotkeyTimer.Tick += (_, _) => PollHotkeys(viewModel);
        _hotkeyTimer.Start();
    }

    private void PollHotkeys(MainWindowViewModel viewModel)
    {
        var ctrlAlt = IsKeyDown(VkControl) && IsKeyDown(VkMenu);
        var session = ctrlAlt && IsKeyDown(VkS);
        var mute = ctrlAlt && IsKeyDown(VkM);
        var toggleWindow = ctrlAlt && IsKeyDown(VkH);

        if (session && !_sessionKeyDown)
        {
            _ = viewModel.ToggleSessionAsync();
        }

        if (mute && !_muteKeyDown)
        {
            viewModel.ToggleMute();
        }

        if (toggleWindow && !_windowKeyDown)
        {
            ToggleMainWindowVisibility();
        }

        _sessionKeyDown = session;
        _muteKeyDown = mute;
        _windowKeyDown = toggleWindow;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;
}
