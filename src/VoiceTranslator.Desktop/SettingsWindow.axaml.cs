using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 独立设置窗口：与主窗口共用同一个视图模型（<see cref="MainWindowViewModel"/>），
/// 因此「未保存的更改」提示、保存结果与主窗口一致；密钥输入框只显示圆点，已保存的密钥不回显（NFR-08）。
/// 由主窗口顶部「设置」按钮打开，同一时刻只保留一个实例。
/// </summary>
public partial class SettingsWindow : Window
{
    private MainWindowViewModel? _viewModel;

    public SettingsWindow() => AvaloniaXamlLoader.Load(this);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (DataContext is MainWindowViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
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
}
