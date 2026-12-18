using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 独立字幕浮窗（FR-505）：置顶、无任务栏、无系统边框，整块可拖动；
/// 数据上下文与主窗口共用，字幕文本随会话实时刷新。
/// 新字幕到达时自动停在最新一行；用户手动往上翻看历史时不抢回，滚回底部后自动恢复跟随。
/// </summary>
public partial class SubtitleWindow : Window
{
    private readonly ScrollViewer? _scroll;

    /// <summary>是否跟随最新一行：用户往上翻时置 false，回到底部自动置回 true。</summary>
    private bool _followTail = true;

    public SubtitleWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _scroll = this.FindControl<ScrollViewer>("SubtitleScroll");
        if (_scroll is not null)
        {
            _scroll.ScrollChanged += OnScrollChanged;
            // 新文本先触发布局，Extent 要等一轮布局结束才更新：布局结束后再贴底一次，
            // 否则按旧的 Extent 贴底会停在倒数第二行附近。
            _scroll.LayoutUpdated += (_, _) =>
            {
                if (_followTail)
                {
                    ScrollToEnd();
                }
            };
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scroll is null)
        {
            return;
        }

        // 内容高度变化（有新字幕）不是用户滚动：保持原跟随状态，跟随时贴到底部。
        if (Math.Abs(e.ExtentDelta.Y) > 0.5)
        {
            if (_followTail)
            {
                ScrollToEnd();
            }

            return;
        }

        if (Math.Abs(e.OffsetDelta.Y) < 0.5)
        {
            return;
        }

        // 偏移变化只可能来自用户滚动或本类贴底：在底部就恢复跟随，离开底部就停止跟随。
        _followTail = IsAtEnd();
    }

    private bool IsAtEnd()
    {
        if (_scroll is null)
        {
            return true;
        }

        var maxOffset = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        return _scroll.Offset.Y >= maxOffset - 2;
    }

    private void ScrollToEnd()
    {
        if (_scroll is null)
        {
            return;
        }

        var maxOffset = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        if (_scroll.Offset.Y < maxOffset - 0.5)
        {
            _scroll.Offset = new Vector(_scroll.Offset.X, maxOffset);
        }
    }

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
