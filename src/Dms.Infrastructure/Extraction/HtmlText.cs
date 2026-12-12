using System.Net;
using System.Text.RegularExpressions;

namespace Dms.Infrastructure.Extraction;

/// <summary>Wandelt HTML in lesbaren Text um. HTML wird niemals ausgeführt oder ungefiltert angezeigt.</summary>
public static partial class HtmlText
{
    public static string ToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = RemovedBlocks().Replace(html, " ");
        text = Comments().Replace(text, " ");
        text = LineBreakTags().Replace(text, "\n");
        text = CellTags().Replace(text, " | ");
        text = Tags().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = SpaceRuns().Replace(text, " ");
        text = BlankLines().Replace(text, "\n\n");
        return text.Trim();
    }

    public static string? Title(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var match = TitleTag().Match(html);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
    }

    [GeneratedRegex(@"<(script|style|head|noscript|template|svg)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RemovedBlocks();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/tr|/h[1-6]|/table|/section|/article|/blockquote|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakTags();

    [GeneratedRegex(@"<\s*/t[dh]\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex CellTags();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t\u00A0]+")]
    private static partial Regex SpaceRuns();

    [GeneratedRegex(@"\s*\n\s*\n\s*(\n\s*)+")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();
}
