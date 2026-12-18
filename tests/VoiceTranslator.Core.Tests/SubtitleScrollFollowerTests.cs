using VoiceTranslator.Core.Presentation;

namespace VoiceTranslator.Core.Tests;

/// <summary>字幕滚动跟随判断：新行贴底、用户上翻不抢回、回到底部恢复跟随（主窗口与浮窗共用）。</summary>
public sealed class SubtitleScrollFollowerTests
{
    // 视口 100、内容 1000 → 贴底偏移 900。
    private const double Viewport = 100;
    private const double Extent = 1000;
    private const double MaxOffset = Extent - Viewport;

    [Fact]
    public void Content_Growth_Scrolls_To_End_While_Following()
    {
        var follower = new SubtitleScrollFollower();

        Assert.True(follower.FollowTail);
        Assert.True(follower.OnContentGrew());
    }

    [Fact]
    public void User_Scroll_Up_Stops_Following_And_New_Content_Does_Not_Snap_Back()
    {
        var follower = new SubtitleScrollFollower();

        Assert.False(follower.OnOffsetChanged(300, Extent, Viewport, fromSelfScroll: false));
        Assert.False(follower.FollowTail);
        Assert.False(follower.OnContentGrew());
    }

    [Fact]
    public void Scrolling_Back_To_Bottom_Restores_Following()
    {
        var follower = new SubtitleScrollFollower();
        follower.OnOffsetChanged(300, Extent, Viewport, fromSelfScroll: false);

        follower.OnOffsetChanged(MaxOffset, Extent, Viewport, fromSelfScroll: false);

        Assert.True(follower.FollowTail);
        Assert.True(follower.OnContentGrew());
    }

    [Fact]
    public void Self_Scroll_Does_Not_Count_As_User_Scroll()
    {
        var follower = new SubtitleScrollFollower();

        Assert.False(follower.OnOffsetChanged(MaxOffset, Extent, Viewport, fromSelfScroll: true));
        Assert.True(follower.FollowTail);
    }

    [Fact]
    public void Self_Scroll_With_Stale_Extent_Requests_Another_Scroll()
    {
        // 文本刚刷新、Extent 还没算完：按旧高度贴底后仍不在底部，应再贴一次而不是停止跟随。
        var follower = new SubtitleScrollFollower();

        Assert.True(follower.OnOffsetChanged(600, Extent, Viewport, fromSelfScroll: true));
        Assert.True(follower.FollowTail);
    }

    [Fact]
    public void Self_Scroll_When_User_Already_Scrolled_Up_Does_Not_Steal_Back()
    {
        var follower = new SubtitleScrollFollower();
        follower.OnOffsetChanged(300, Extent, Viewport, fromSelfScroll: false);

        Assert.False(follower.OnOffsetChanged(600, Extent, Viewport, fromSelfScroll: true));
        Assert.False(follower.FollowTail);
    }

    [Fact]
    public void At_End_Check_Tolerates_Rounding()
    {
        Assert.True(SubtitleScrollFollower.IsAtEnd(MaxOffset - 1.5, Extent, Viewport));
        Assert.False(SubtitleScrollFollower.IsAtEnd(MaxOffset - 3, Extent, Viewport));
    }

    [Fact]
    public void Layout_Calculations_Handle_Content_Shorter_Than_Viewport()
    {
        Assert.Equal(0, SubtitleScrollFollower.MaxOffset(80, Viewport));
        Assert.True(SubtitleScrollFollower.IsAtEnd(0, 80, Viewport));
        Assert.False(SubtitleScrollFollower.NeedsScroll(0, 80, Viewport));
    }

    [Fact]
    public void Needs_Scroll_Only_For_Real_Gaps()
    {
        Assert.True(SubtitleScrollFollower.NeedsScroll(MaxOffset - 5, Extent, Viewport));
        Assert.False(SubtitleScrollFollower.NeedsScroll(MaxOffset - 0.2, Extent, Viewport));
        Assert.False(SubtitleScrollFollower.NeedsScroll(MaxOffset, Extent, Viewport));
    }
}
