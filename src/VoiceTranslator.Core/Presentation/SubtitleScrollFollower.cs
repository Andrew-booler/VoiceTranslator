namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 字幕区滚动跟随状态机（主窗口与字幕浮窗共用，与界面框架无关）：
/// 新内容到达时贴底；用户手动往上翻看历史时不抢回；滚回底部后自动恢复跟随。
/// 抽成纯逻辑是为了让「跟随 / 不抢回」的判断可以被单测覆盖。
/// </summary>
public sealed class SubtitleScrollFollower
{
    /// <summary>判定「已在底部」的容差（逻辑像素）：滚动条与布局取整会带来零点几像素的偏差。</summary>
    public const double AtEndTolerance = 2;

    /// <summary>写入贴底位置的容差：差距小于该值就不再设 Offset，避免无意义的滚动事件。</summary>
    public const double ScrollTolerance = 0.5;

    /// <summary>是否跟随最新一行：用户往上翻时置 false，回到底部自动置回 true。</summary>
    public bool FollowTail { get; private set; } = true;

    /// <summary>新字幕到达（内容变高）：跟随时返回 true，调用方应贴底。</summary>
    public bool OnContentGrew() => FollowTail;

    /// <summary>
    /// 滚动偏移变化。<paramref name="fromSelfScroll"/> 为 true 表示本次偏移由自身贴底写入引起，
    /// 不代表用户意图，因此不改跟随状态；若贴底后仍不在底部（Extent 尚未更新完），返回 true 要求再贴一次。
    /// 用户滚动时：回到底部恢复跟随，离开底部停止跟随。
    /// </summary>
    public bool OnOffsetChanged(double offsetY, double extentHeight, double viewportHeight, bool fromSelfScroll)
    {
        if (fromSelfScroll)
        {
            return FollowTail && !IsAtEnd(offsetY, extentHeight, viewportHeight);
        }

        FollowTail = IsAtEnd(offsetY, extentHeight, viewportHeight);
        return false;
    }

    /// <summary>贴底的目标偏移（内容不足一屏时为 0）。</summary>
    public static double MaxOffset(double extentHeight, double viewportHeight) =>
        Math.Max(0, extentHeight - viewportHeight);

    /// <summary>当前是否已在底部（容差内）。</summary>
    public static bool IsAtEnd(double offsetY, double extentHeight, double viewportHeight) =>
        offsetY >= MaxOffset(extentHeight, viewportHeight) - AtEndTolerance;

    /// <summary>是否还需要写入贴底（与底部的差距超过写入容差）。</summary>
    public static bool NeedsScroll(double offsetY, double extentHeight, double viewportHeight) =>
        offsetY < MaxOffset(extentHeight, viewportHeight) - ScrollTolerance;
}
