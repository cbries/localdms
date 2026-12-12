using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Dms.Core.Text;

/// <summary>Textbereinigung für Index, Anzeige und Vergleich.</summary>
public static partial class TextNormalizer
{
    /// <summary>Bereinigt extrahierten Text: Steuerzeichen entfernen, Silbentrennung am Zeilenende auflösen, Leerraum normalisieren.</summary>
    public static string CleanExtractedText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (c == '\0') continue;
            if (c == '\r') continue;
            if (c == '\u00AD') continue; // weiches Trennzeichen
            if (c == '\f') { sb.Append('\n'); continue; }
            if (char.IsControl(c) && c != '\n' && c != '\t') { sb.Append(' '); continue; }
            if (c is '\u00A0' or '\u2007' or '\u202F') { sb.Append(' '); continue; }
            sb.Append(c);
        }
        var cleaned = HyphenatedLineBreak().Replace(sb.ToString(), "$1$2");
        cleaned = TrailingSpaces().Replace(cleaned, "\n");
        cleaned = ManyNewLines().Replace(cleaned, "\n\n");
        cleaned = ManySpaces().Replace(cleaned, " ");
        return cleaned.Trim();
    }

    /// <summary>Ersetzt Umlaute/ß durch ASCII-Umschreibungen und entfernt diakritische Zeichen (für Schlüssel und tolerante Vergleiche).</summary>
    public static string FoldGerman(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case 'ä': sb.Append("ae"); break;
                case 'ö': sb.Append("oe"); break;
                case 'ü': sb.Append("ue"); break;
                case 'Ä': sb.Append("Ae"); break;
                case 'Ö': sb.Append("Oe"); break;
                case 'Ü': sb.Append("Ue"); break;
                case 'ß': sb.Append("ss"); break;
                default: sb.Append(c); break;
            }
        }
        var decomposed = sb.ToString().Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) result.Append(c);
        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Vergleichsschlüssel für Namen (z. B. Korrespondenten): klein, gefaltet, Rechtsformzusätze entfernt.</summary>
    public static string NameKey(string name)
    {
        var folded = FoldGerman(name.ToLowerInvariant());
        folded = LegalForm().Replace(folded, " ");
        var sb = new StringBuilder();
        foreach (var c in folded)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Normalisiert Kennungen (Rechnungs-/Kundennummern, IBAN) für exakte Suche: nur Buchstaben/Ziffern, Großschreibung.</summary>
    public static string NormalizeIdentifier(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    public static string Truncate(string? text, int maxLength, string suffix = "…")
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text ?? string.Empty;
        return text[..Math.Max(0, maxLength - suffix.Length)].TrimEnd() + suffix;
    }

    /// <summary>Entfernt Zeichen, die in Dateinamen problematisch sind (für Exporte und Downloads).</summary>
    public static string SafeFileName(string name, int maxLength = 120)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(invalid.Contains(c) || char.IsControl(c) || c is '"' or '\'' or '`' or '/' or '\\' or ':' or '*' or '?' or '<' or '>' or '|' ? '_' : c);
        var result = ManySpaces().Replace(sb.ToString(), " ").Trim().Trim('.');
        if (result.Length == 0) result = "dokument";
        return result.Length > maxLength ? result[..maxLength].Trim() : result;
    }

    [GeneratedRegex(@"(\p{Ll})-\n(\p{Ll})")]
    private static partial Regex HyphenatedLineBreak();
    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpaces();
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewLines();
    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex ManySpaces();
    [GeneratedRegex(@"\b(gmbh|ag|kg|ohg|ug|e\s?v|e\s?k|mbh|co|ltd|inc|llc|se|kgaa|haftungsbeschraenkt|und|&)\b")]
    private static partial Regex LegalForm();
}
