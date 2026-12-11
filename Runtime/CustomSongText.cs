using System.Text.RegularExpressions;

namespace StageTourCustomSongs;

internal static class CustomSongText
{
    // Preserve Unicode shaping characters, including joiners and emoji variation selectors.
    private static readonly Regex InvisibleControls = new(
        @"[\u0000-\u0008\u000E-\u001F\u007F-\u0084\u0086-\u009F\u00AD\u061C\u200B\u200E\u200F\u202A-\u202E\u2060\u2066-\u206F\uFEFF]",
        RegexOptions.CultureInvariant);

    // Match formatting names explicitly so ordinary angle brackets remain in titles.
    private static readonly Regex RichTextTags = new(
        @"<
        (?:
            [#](?:[a-f0-9]{3,4}|[a-f0-9]{6}|[a-f0-9]{8})
            |
            /?(?:
                (?<separator>br|page|space)
                | a|action|align|allcaps|alpha|b|color|cspace|em|font|font-weight|gradient
                | i|img|indent|line-height|line-indent|link|lowercase|margin|margin-left|margin-right
                | mark|material|mspace|nobr|noparse|pos|quad|rotate|s|size|smallcaps|sprite
                | strikethrough|strong|style|sub|sup|u|uppercase|voffset|width
            )
            (?:(?=[=\s])(?:[^<>""']|""[^<""]*""|'[^<']*')*|/?)
        )>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace);

    private static readonly Regex InlineWhitespace = new(@"[ \t\r\n\v\f\u0085\u2028\u2029]+", RegexOptions.CultureInvariant);

    internal static string Clean(string value, string fallback = "")
    {
        var cleaned = CleanValue(value);
        return cleaned.Length == 0 ? CleanValue(fallback) : cleaned;
    }

    private static string CleanValue(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var text = InvisibleControls.Replace(value, string.Empty);
        if (text.IndexOf('<') >= 0)
            text = RichTextTags.Replace(text, match => match.Groups["separator"].Success ? " " : string.Empty);
        return InlineWhitespace.Replace(text, " ").Trim();
    }
}
