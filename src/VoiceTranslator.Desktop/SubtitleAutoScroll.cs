using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Desktop;

/// <summary>
/// 字幕区自动滚动（主窗口与字幕浮窗共用同一份逻辑）：新内容自动贴底，用户往上翻看历史时不抢回，
/// 滚回底部后自动恢复跟随。判断交给 <see cref="SubtitleScrollFollower"/>（有单测），这里只做 Avalonia 接线。
/// 贴底请求排到 Render 优先级执行（布局之后、绘制之前）：同一帧内多次文本刷新只贴一次，
/// 且始终按最新的 Extent 计算目标偏移，避免逐次改偏移造成的抖动与「停在倒数第二行」。
/// </summary>
public static class SubtitleAutoScroll
{
    /// <summary>在 XAML 里给 ScrollViewer 打开本行为。</summary>
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>("IsEnabled", typeof(SubtitleAutoScroll));

    private static readonly AttachedProperty<ScrollState?> StateProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, ScrollState?>("State", typeof(SubtitleAutoScroll));

    static SubtitleAutoScroll()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((scroll, args) =>
        {
            // 每个 ScrollViewer 只挂一次；重复打开（模板重建）不会叠加订阅。
            if (args.GetNewValue<bool>() && scroll.GetValue(StateProperty) is null)
            {
                scroll.SetValue(StateProperty, new ScrollState(scroll));
            }
        });
    }

    public static void SetIsEnabled(ScrollViewer scroll, bool value) => scroll.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(ScrollViewer scroll) => scroll.GetValue(IsEnabledProperty);

    private sealed class ScrollState
    {
        private readonly ScrollViewer _scroll;
        private readonly SubtitleScrollFollower _follower = new();

        /// <summary>本次偏移变化由自身贴底写入引起，不代表用户意图。</summary>
        private bool _selfScrolling;

        /// <summary>已排队一次贴底：同帧内的多次刷新合并成一次。</summary>
        private bool _scrollQueued;

        public ScrollState(ScrollViewer scroll)
        {
            _scroll = scroll;
            scroll.ScrollChanged += OnScrollChanged;
        }

        private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            // 内容变高（有新字幕）：不是用户滚动，跟随时贴底。
            if (e.ExtentDelta.Y > 0.5)
            {
                if (_follower.OnContentGrew())
                {
                    QueueScrollToEnd();
                }

                return;
            }

            if (Math.Abs(e.OffsetDelta.Y) < 0.5)
            {
                return;
            }

            var selfScroll = _selfScrolling;
            _selfScrolling = false;

            // 偏移变化只可能来自用户滚动或本类贴底：在底部恢复跟随，离开底部停止跟随。
            if (_follower.OnOffsetChanged(_scroll.Offset.Y, _scroll.Extent.Height, _scroll.Viewport.Height, selfScroll))
            {
                QueueScrollToEnd();
            }
        }

        private void QueueScrollToEnd()
        {
            if (_scrollQueued)
            {
                return;
            }

            _scrollQueued = true;
            Dispatcher.UIThread.Post(
                () =>
                {
                    _scrollQueued = false;

                    // 排队期间用户可能已经往上翻：不抢回。
                    if (!_follower.FollowTail)
                    {
                        return;
                    }

                    ScrollToEnd();
                },
                // Render 优先级在布局之后、绘制之前：Extent 已是本轮布局的新值，
                // 且同一帧内不会先画到旧位置再跳。
                DispatcherPriority.Render);
        }

        private void ScrollToEnd()
        {
            var offset = _scroll.Offset;
            var extent = _scroll.Extent.Height;
            var viewport = _scroll.Viewport.Height;
            if (!SubtitleScrollFollower.NeedsScroll(offset.Y, extent, viewport))
            {
                return;
            }

            _selfScrolling = true;
            _scroll.Offset = new Vector(offset.X, SubtitleScrollFollower.MaxOffset(extent, viewport));
        }
    }
}
