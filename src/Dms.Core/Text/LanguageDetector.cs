namespace Dms.Core.Text;

/// <summary>Leichtgewichtige Spracherkennung (Deutsch/Englisch) über Stoppworthäufigkeiten.</summary>
public static class LanguageDetector
{
    private static readonly HashSet<string> German = new(StringComparer.OrdinalIgnoreCase)
    { "der", "die", "das", "und", "ist", "nicht", "mit", "für", "auf", "den", "dem", "des", "ein", "eine", "einer", "sie", "wir", "ihr", "ihre", "bitte", "wird", "werden", "sehr", "geehrte", "geehrter", "zur", "zum", "vom", "bei", "über", "unter", "nach", "rechnung", "betrag" };

    private static readonly HashSet<string> English = new(StringComparer.OrdinalIgnoreCase)
    { "the", "and", "is", "not", "with", "for", "on", "of", "to", "a", "an", "you", "we", "your", "our", "please", "will", "be", "dear", "this", "that", "are", "from", "invoice", "amount", "by" };

    /// <returns>"de", "en" oder null, wenn keine Aussage möglich ist.</returns>
    public static string? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int de = 0, en = 0, total = 0;
        foreach (var raw in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var w = raw.Trim('.', ',', ';', ':', '!', '?', '(', ')', '"', '\'');
            if (w.Length == 0) continue;
            total++;
            if (German.Contains(w)) de++;
            if (English.Contains(w)) en++;
            if (total > 4000) break;
        }
        if (de + en < 3) return null;
        if (text.Any(c => c is 'ä' or 'ö' or 'ü' or 'ß' or 'Ä' or 'Ö' or 'Ü')) de += 2;
        return de >= en ? "de" : "en";
    }
}
