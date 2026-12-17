using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 独立字幕浮窗（FR-505）：置顶、无任务栏、无系统边框，整块可拖动；
/// 数据上下文与主窗口共用，字幕文本随会话实时刷新。关闭按钮只隐藏，主窗口可再次打开。
/// </summary>
public partial class SubtitleWindow : Window
{
    public SubtitleWindow() => AvaloniaXamlLoader.Load(this);

    private void DragArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void Hide_Click(object? sender, RoutedEventArgs e) => Hide();
}
