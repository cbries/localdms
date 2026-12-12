using System.Text;

namespace Dms.Core.Search;

/// <summary>Ein Suchbegriff: einzelnes Wort oder Phrase (mehrere Wörter in fester Reihenfolge).</summary>
public sealed record QueryTerm(IReadOnlyList<string> Words, bool Prefix, bool Excluded)
{
    public bool IsPhrase => Words.Count > 1;
    public string Display => IsPhrase ? "\"" + string.Join(' ', Words) + "\"" : Words[0] + (Prefix ? "*" : "");
}

/// <summary>Eine UND-verknüpfte Klausel; mehrere Alternativen darin sind ODER-verknüpft.</summary>
public sealed record QueryClause(IReadOnlyList<QueryTerm> Alternatives);

public sealed class ParsedQuery
{
    public List<QueryClause> Clauses { get; } = [];
    public Dictionary<string, string> Filters { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Text ohne Operatoren und Filter – Grundlage für semantische Suche und Trigrammvergleich.</summary>
    public string FreeText { get; set; } = string.Empty;
    /// <summary>Positive Begriffe in Originalschreibweise (ohne Filter, Operatoren und Ausschlüsse) – Grundlage für Kennungen und Beträge.</summary>
    public List<string> RawTerms { get; } = [];
    /// <summary>Ausgeschlossene Begriffe in Originalschreibweise (ohne das führende „-“) – Grundlage für den Ausschluss von Kennungen.</summary>
    public List<string> ExcludedRawTerms { get; } = [];
    public string Original { get; init; } = string.Empty;

    public bool IsEmpty => Clauses.Count == 0;
    public IEnumerable<QueryTerm> PositiveTerms => Clauses.SelectMany(c => c.Alternatives).Where(t => !t.Excluded);
    public IEnumerable<QueryTerm> ExcludedTerms => Clauses.SelectMany(c => c.Alternatives).Where(t => t.Excluded);
    public IEnumerable<string> PositiveWords => PositiveTerms.SelectMany(t => t.Words).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Parser für die Suchsyntax:
/// <list type="bullet">
/// <item><c>"exakte phrase"</c></item>
/// <item><c>-ausschluss</c>, <c>-"ausgeschlossene phrase"</c></item>
/// <item><c>heizung OR wärmepumpe</c> (auch <c>ODER</c>, <c>|</c>)</item>
/// <item><c>versich*</c> (Präfix)</item>
/// <item>Filter: <c>jahr:2024</c>, <c>typ:rechnung</c>, <c>kategorie:wohnen</c>, <c>tag:steuer</c>, <c>von:stadtwerke</c>, <c>format:pdf</c></item>
/// </list>
/// </summary>
public static class SearchQueryParser
{
    public static readonly IReadOnlySet<string> FilterKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { "jahr", "year", "typ", "type", "kategorie", "category", "tag", "von", "from", "korrespondent", "format", "status", "steuer" };

    public const int MaxTerms = 32;
    public const int MaxWordLength = 64;

    public static ParsedQuery Parse(string? input)
    {
        var query = new ParsedQuery { Original = input ?? string.Empty };
        if (string.IsNullOrWhiteSpace(input)) return query;
        if (input.Length > 1000) input = input[..1000];

        var tokens = Tokenize(input);
        var free = new StringBuilder();
        var pendingOr = false;
        foreach (var token in tokens)
        {
            if (!token.Quoted && token.Text is "OR" or "ODER" or "|")
            {
                pendingOr = query.Clauses.Count > 0;
                continue;
            }

            if (!token.Quoted && TryParseFilter(token.Text, out var key, out var value))
            {
                query.Filters[key] = value;
                pendingOr = false;
                continue;
            }

            var text = token.Text;
            var excluded = token.Excluded;
            var prefix = false;
            if (!token.Quoted && text.StartsWith('-') && text.Length > 1) { excluded = true; text = text[1..]; }
            if (!token.Quoted && text.EndsWith('*') && text.Length > 1) { prefix = true; text = text.TrimEnd('*'); }

            var words = SplitWords(text);
            if (words.Count == 0) continue;
            // Zusammengesetzte Begriffe wie "Max-Mustermann" oder "AB/123" werden als Phrase behandelt.
            var term = new QueryTerm(words, prefix && words.Count == 1, excluded);
            if (!excluded)
            {
                if (free.Length > 0) free.Append(' ');
                free.Append(string.Join(' ', words));
                query.RawTerms.Add(text);
            }
            else query.ExcludedRawTerms.Add(text);

            if (pendingOr && !excluded && query.Clauses.Count > 0)
            {
                var last = query.Clauses[^1];
                query.Clauses[^1] = new QueryClause([.. last.Alternatives, term]);
            }
            else
            {
                query.Clauses.Add(new QueryClause([term]));
            }
            pendingOr = false;
            if (query.Clauses.Count >= MaxTerms) break;
        }

        // Nur Ausschlüsse ohne positive Begriffe ergeben keine sinnvolle Suche.
        if (!query.PositiveTerms.Any())
        {
            query.Clauses.Clear();
            query.ExcludedRawTerms.Clear();
        }
        query.FreeText = free.ToString();
        return query;
    }

    private static bool TryParseFilter(string token, out string key, out string value)
    {
        key = value = string.Empty;
        var colon = token.IndexOf(':');
        if (colon <= 0 || colon == token.Length - 1) return false;
        var candidate = token[..colon];
        if (!FilterKeys.Contains(candidate)) return false;
        key = candidate.ToLowerInvariant() switch
        {
            "year" => "jahr",
            "type" => "typ",
            "category" => "kategorie",
            "from" or "korrespondent" => "von",
            var k => k,
        };
        value = token[(colon + 1)..].Trim('"');
        return value.Length > 0;
    }

    /// <summary>Zerlegt einen Begriff in Wörter aus Buchstaben und Ziffern (alle Sonderzeichen sind Trenner).</summary>
    public static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) current.Append(char.ToLowerInvariant(c));
            else if (current.Length > 0) { words.Add(Clip(current.ToString())); current.Clear(); }
        }
        if (current.Length > 0) words.Add(Clip(current.ToString()));
        return words;

        static string Clip(string w) => w.Length > MaxWordLength ? w[..MaxWordLength] : w;
    }

    private readonly record struct Token(string Text, bool Quoted, bool Excluded = false);

    private static List<Token> Tokenize(string input)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < input.Length)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            // -"…" schließt die ganze Phrase aus.
            var excludedPhrase = c == '-' && i + 1 < input.Length && IsOpeningQuote(input[i + 1]);
            if (excludedPhrase) c = input[++i];
            if (IsOpeningQuote(c))
            {
                var end = input.IndexOfAny(['"', '“', '”'], i + 1);
                if (end < 0) end = input.Length;
                var phrase = input[(i + 1)..end];
                if (!string.IsNullOrWhiteSpace(phrase)) tokens.Add(new Token(phrase, true, excludedPhrase));
                i = end + 1;
                continue;
            }
            var start = i;
            // Filterwerte in Anführungszeichen: kategorie:"Energie und Versorgung"
            while (i < input.Length && !char.IsWhiteSpace(input[i]))
            {
                if (input[i] == ':' && i + 1 < input.Length && input[i + 1] == '"')
                {
                    var close = input.IndexOf('"', i + 2);
                    i = close < 0 ? input.Length : close + 1;
                    break;
                }
                i++;
            }
            tokens.Add(new Token(input[start..i], false));
        }
        return tokens;
    }

    private static bool IsOpeningQuote(char c) => c is '"' or '„' or '“' or '”';
}
