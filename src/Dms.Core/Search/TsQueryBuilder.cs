using System.Text;

namespace Dms.Core.Search;

/// <summary>
/// Erzeugt aus einer <see cref="ParsedQuery"/> einen syntaktisch immer gültigen Ausdruck für PostgreSQL <c>to_tsquery</c>.
/// Alle Wörter bestehen nur aus Buchstaben/Ziffern und werden zusätzlich in Hochkommas gesetzt, sodass keine
/// Operator-Injektion möglich ist. Optional werden Wörter um ähnliche Begriffe aus dem Suchlexikon erweitert
/// (Tippfehler, Wortzusammensetzungen).
/// </summary>
public static class TsQueryBuilder
{
    public static string? Build(ParsedQuery query, Func<string, IReadOnlyCollection<string>>? expansions = null, bool prefixAll = false)
    {
        if (query.IsEmpty) return null;
        var parts = new List<string>();
        foreach (var clause in query.Clauses)
        {
            var alternatives = new List<string>();
            foreach (var term in clause.Alternatives)
            {
                var expression = BuildTerm(term, expansions, prefixAll);
                if (expression is null) continue;
                alternatives.Add(term.Excluded ? "!" + expression : expression);
            }
            if (alternatives.Count == 0) continue;
            parts.Add(alternatives.Count == 1 ? alternatives[0] : "(" + string.Join(" | ", alternatives) + ")");
        }
        // Mindestens ein positiver Teil wird benötigt.
        if (!parts.Any(p => !p.StartsWith('!'))) return null;
        return string.Join(" & ", parts);
    }

    /// <summary>ODER-Verknüpfung einzelner Begriffe (z. B. aller Ausschlüsse): Phrasen bleiben Phrasen, Präfixe bleiben Präfixe.</summary>
    public static string? BuildAny(IEnumerable<QueryTerm> terms)
    {
        var parts = terms.Select(t => BuildTerm(t, null, false)).OfType<string>().Distinct().ToList();
        return parts.Count == 0 ? null : string.Join(" | ", parts);
    }

    private static string? BuildTerm(QueryTerm term, Func<string, IReadOnlyCollection<string>>? expansions, bool prefixAll)
    {
        var words = term.Words.Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return null;
        if (words.Count > 1)
            return "(" + string.Join(" <-> ", words.Select(w => Quote(w, false))) + ")";

        var word = words[0];
        var prefix = term.Prefix || (prefixAll && word.Length >= 3 && !term.Excluded);
        var main = Quote(word, prefix);
        if (term.Excluded || expansions is null) return main;
        var extra = expansions(word).Where(e => !string.Equals(e, word, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
        if (extra.Count == 0) return main;
        var sb = new StringBuilder("(").Append(main);
        foreach (var e in extra)
        {
            var safe = Sanitize(e);
            if (safe.Length == 0) continue;
            sb.Append(" | ").Append(Quote(safe, false));
        }
        return sb.Append(')').ToString();
    }

    private static string Quote(string word, bool prefix) => "'" + Sanitize(word) + "'" + (prefix ? ":*" : string.Empty);

    /// <summary>Lässt nur Buchstaben und Ziffern zu.</summary>
    public static string Sanitize(string word)
    {
        var sb = new StringBuilder(word.Length);
        foreach (var c in word)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
