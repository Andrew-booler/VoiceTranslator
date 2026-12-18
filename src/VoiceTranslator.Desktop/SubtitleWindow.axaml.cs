using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 独立字幕浮窗（FR-505）：置顶、无任务栏、无系统边框，整块可拖动；
/// 数据上下文与主窗口共用，字幕文本随会话实时刷新。
/// 自动滚动（新行贴底 / 上翻不抢回）由 XAML 上的 <see cref="SubtitleAutoScroll"/> 提供，与主窗口同一份实现。
/// </summary>
public partial class SubtitleWindow : Window
{
    public SubtitleWindow() => AvaloniaXamlLoader.Load(this);

    private void DragArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 底部按钮上的按下不应被当成拖动起点：事件从按钮冒泡到整块拖动区，
        // 若不排除会在按下时开始拖窗，按钮的 Click 反而失效。
        if (e.Source is Button)
        {
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void Hide_Click(object? sender, RoutedEventArgs e) => Hide();
}
