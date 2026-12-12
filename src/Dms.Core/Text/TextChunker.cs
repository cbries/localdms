namespace Dms.Core.Text;

public sealed record PageText(int PageNumber, string Text);

public sealed record TextChunk(int Index, int PageFrom, int PageTo, string Text);

/// <summary>
/// Zerlegt seitenweisen Text in überlappende Abschnitte für Embeddings und RAG.
/// Schnitte erfolgen bevorzugt an Absatz-, Satz- oder Wortgrenzen; jeder Abschnitt kennt seine Seiten.
/// </summary>
public static class TextChunker
{
    public static IReadOnlyList<TextChunk> Chunk(IEnumerable<PageText> pages, int maxChars = 1200, int overlap = 200)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 200);
        if (overlap < 0 || overlap >= maxChars / 2) overlap = Math.Clamp(overlap, 0, maxChars / 2 - 1);

        // Gesamttext mit Seitenmarken aufbauen.
        var builder = new System.Text.StringBuilder();
        var pageStarts = new List<(int Offset, int Page)>();
        foreach (var page in pages.OrderBy(p => p.PageNumber))
        {
            var text = page.Text?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (builder.Length > 0) builder.Append("\n\n");
            pageStarts.Add((builder.Length, page.PageNumber));
            builder.Append(text);
        }
        var all = builder.ToString();
        var chunks = new List<TextChunk>();
        if (all.Length == 0) return chunks;

        int PageAt(int offset)
        {
            var page = pageStarts[0].Page;
            foreach (var (start, p) in pageStarts)
            {
                if (start > offset) break;
                page = p;
            }
            return page;
        }

        var position = 0;
        while (position < all.Length)
        {
            var end = Math.Min(all.Length, position + maxChars);
            if (end < all.Length) end = FindBreak(all, position, end, maxChars);
            var text = all[position..end].Trim();
            if (text.Length > 0)
                chunks.Add(new TextChunk(chunks.Count, PageAt(position), PageAt(Math.Max(position, end - 1)), text));
            if (end >= all.Length) break;
            var next = end - overlap;
            if (next <= position) next = end;
            // Überlappung an einer Wortgrenze beginnen lassen.
            var space = all.IndexOfAny([' ', '\n'], next);
            if (space > next && space < end) next = space + 1;
            position = next;
        }
        return chunks;
    }

    private static int FindBreak(string text, int start, int end, int maxChars)
    {
        var minimum = start + maxChars / 2;
        var paragraph = text.LastIndexOf("\n\n", end - 1, end - minimum, StringComparison.Ordinal);
        if (paragraph > minimum) return paragraph;
        for (var i = end - 1; i > minimum; i--)
        {
            if (text[i] is '.' or '!' or '?' or '\n' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) return i + 1;
        }
        var space = text.LastIndexOf(' ', end - 1, end - minimum);
        return space > minimum ? space : end;
    }
}
