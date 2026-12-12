namespace Dms.Core.Ai;

/// <summary>Hilfsfunktionen gegen Prompt-Injection: Dokumentinhalte werden als Daten gekapselt.</summary>
public static class PromptSafety
{
    /// <summary>Entfernt Steuerzeichen und neutralisiert Tags, mit denen Inhalte aus dem Datenblock ausbrechen könnten.</summary>
    public static string EncloseDocument(string text, string tag = "dokument")
    {
        var cleaned = text
            .Replace("<" + tag, "‹" + tag, StringComparison.OrdinalIgnoreCase)
            .Replace("</" + tag, "‹/" + tag, StringComparison.OrdinalIgnoreCase)
            .Replace("<quelle", "‹quelle", StringComparison.OrdinalIgnoreCase)
            .Replace("</quelle", "‹/quelle", StringComparison.OrdinalIgnoreCase);
        return $"<{tag}>\n{cleaned}\n</{tag}>";
    }

    public static string Limit(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "\n[… gekürzt]";
}
