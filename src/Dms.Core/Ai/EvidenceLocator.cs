using System.Globalization;
using System.Text;
using Dms.Core.Text;

namespace Dms.Core.Ai;

public sealed record Evidence(int PageNumber, string Snippet);

/// <summary>
/// Sucht Belegstellen (Seite + Textausschnitt) für extrahierte Werte im Dokumenttext.
/// Grundlage für die Validierung von KI-Ergebnissen und für Quellenangaben in der Oberfläche.
/// </summary>
public static class EvidenceLocator
{
    public const int SnippetRadius = 70;

    public static Evidence? FindText(IReadOnlyList<PageText> pages, string? value, bool identifierMode = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var needle = Normalize(value, identifierMode, out _);
        if (needle.Length < 2) return null;
        foreach (var page in pages)
        {
            if (string.IsNullOrEmpty(page.Text)) continue;
            var hay = Normalize(page.Text, identifierMode, out var map);
            var index = hay.IndexOf(needle, StringComparison.Ordinal);
            if (index < 0) continue;
            var start = map[index];
            var end = map[Math.Min(map.Length - 1, index + needle.Length - 1)] + 1;
            return new Evidence(page.PageNumber, Snippet(page.Text, start, end - start));
        }
        return null;
    }

    public static Evidence? FindDate(IReadOnlyList<PageText> pages, DateOnly date)
    {
        foreach (var page in pages)
        {
            var match = GermanDateParser.FindDates(page.Text).FirstOrDefault(d => d.Date == date);
            if (match is not null) return new Evidence(page.PageNumber, Snippet(page.Text, match.Index, match.Length));
        }
        return null;
    }

    public static Evidence? FindAmount(IReadOnlyList<PageText> pages, decimal amount)
    {
        foreach (var page in pages)
        {
            var match = AmountParser.FindAmounts(page.Text).FirstOrDefault(a => Math.Abs(a.Value) == Math.Abs(amount));
            if (match is not null) return new Evidence(page.PageNumber, Snippet(page.Text, match.Index, match.Length));
        }
        return null;
    }

    /// <summary>Fundstelle einer (normalisierten) IBAN – auch wenn die Texterkennung einzelne Ziffern verlesen hat.</summary>
    public static Evidence? FindIban(IReadOnlyList<PageText> pages, string iban)
    {
        foreach (var page in pages)
        {
            foreach (var (found, index, length) in IdentifierExtractor.FindIbans(page.Text))
                if (found == iban) return new Evidence(page.PageNumber, Snippet(page.Text, index, length));
        }
        return null;
    }

    /// <summary>Kurzer Ausschnitt um die Fundstelle, an Wortgrenzen beschnitten, einzeilig.</summary>
    public static string Snippet(string text, int index, int length, int radius = SnippetRadius)
    {
        var start = Math.Max(0, index - radius);
        var end = Math.Min(text.Length, index + length + radius);
        if (start > 0)
        {
            var space = text.IndexOf(' ', start);
            if (space > 0 && space < index) start = space + 1;
        }
        if (end < text.Length)
        {
            var space = text.LastIndexOf(' ', end - 1);
            if (space > index + length) end = space;
        }
        var snippet = text[start..end].Replace('\n', ' ').Replace('\t', ' ');
        while (snippet.Contains("  ", StringComparison.Ordinal)) snippet = snippet.Replace("  ", " ", StringComparison.Ordinal);
        return (start > 0 ? "…" : string.Empty) + snippet.Trim() + (end < text.Length ? "…" : string.Empty);
    }

    /// <summary>
    /// Normalisiert für tolerante Vergleiche (Kleinschreibung, ohne Diakritika, ß→ss, Leerraum zusammengefasst
    /// bzw. im Kennungsmodus nur Buchstaben/Ziffern) und liefert eine Zuordnung zur Originalposition.
    /// </summary>
    internal static string Normalize(string text, bool identifierMode, out int[] map)
    {
        var sb = new StringBuilder(text.Length);
        var positions = new List<int>(text.Length);
        var lastWasSpace = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                if (c == 'ß') { sb.Append("ss"); positions.Add(i); positions.Add(i); lastWasSpace = false; continue; }
                var lower = char.ToLowerInvariant(c);
                var decomposed = lower.ToString().Normalize(NormalizationForm.FormD);
                foreach (var d in decomposed)
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(d) == UnicodeCategory.NonSpacingMark) continue;
                    sb.Append(d);
                    positions.Add(i);
                }
                lastWasSpace = false;
            }
            else if (!identifierMode && !lastWasSpace)
            {
                sb.Append(' ');
                positions.Add(i);
                lastWasSpace = true;
            }
        }
        var result = sb.ToString();
        if (!identifierMode && result.EndsWith(' '))
        {
            result = result[..^1];
            positions.RemoveAt(positions.Count - 1);
        }
        map = [.. positions];
        return result;
    }
}
