using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Presentation;

/// <summary>
/// 字幕行格式化（FR-505、Q-06）：把一段的文字按模式折成字幕行。
/// 纯函数，不碰界面控件，便于单测覆盖「双语 / 仅译文 / 关闭」与缺文本的边界。
/// </summary>
public static class SubtitleFormatter
{
    /// <summary>返回该段应显示的字幕文本；无内容或模式关闭时返回空串。</summary>
    public static string Format(SegmentSummary segment, SubtitleMode mode)
    {
        ArgumentNullException.ThrowIfNull(segment);

        if (mode == SubtitleMode.Off)
        {
            return string.Empty;
        }

        var source = Normalize(segment.SourceText);
        var translated = Normalize(segment.TranslatedText);

        if (mode == SubtitleMode.Bilingual)
        {
            if (source.Length > 0 && translated.Length > 0)
            {
                return source + "\n" + translated;
            }

            return translated.Length > 0 ? translated : source;
        }

        // 仅译文：没有译文就不显示，避免把原文误当译文。
        return translated;
    }

    private static string Normalize(string? text) => text?.Trim() ?? string.Empty;
}
