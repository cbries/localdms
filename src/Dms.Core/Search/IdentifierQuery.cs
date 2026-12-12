using System.Globalization;
using System.Text.RegularExpressions;
using Dms.Core.Text;

namespace Dms.Core.Search;

/// <summary>
/// Normalisierte Kennungen, Beträge und Datumsangaben einer Suchanfrage für den Abgleich mit den extrahierten Kennungen
/// (Schreibweise wie <see cref="IdentifierExtractor"/>). Ausschlüsse, Filter und Operatoren werden nicht berücksichtigt.
/// </summary>
public sealed partial record IdentifierQuery(string[] Exact, string[] Like, string[] Amounts, string[] Dates)
{
    public bool IsEmpty => Exact.Length == 0 && Like.Length == 0 && Amounts.Length == 0 && Dates.Length == 0;

    public static IdentifierQuery From(ParsedQuery parsed)
    {
        var exact = new HashSet<string>();
        var like = new HashSet<string>();
        var amounts = new HashSet<string>();
        var dates = new HashSet<string>();

        var whole = TextNormalizer.NormalizeIdentifier(string.Join(' ', parsed.RawTerms));
        if (whole.Length >= 5 && whole.Any(char.IsDigit))
        {
            exact.Add(whole);
            like.Add("%" + whole + "%");
        }
        foreach (var raw in parsed.RawTerms.SelectMany(t => t.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)))
        {
            var token = raw.Trim(',', ';', '(', ')', '<', '>', '-');
            if (token.Length == 0) continue;
            var address = token.TrimEnd('.');
            if (IdentifierExtractor.IsEmailAddress(address))
            {
                exact.Add(address.ToLowerInvariant());
                continue;
            }
            if (AmountLike().IsMatch(token) && AmountParser.TryParse(token, out var amount))
                amounts.Add(Math.Abs(amount).ToString("0.00", CultureInfo.InvariantCulture));
            if (GermanDateParser.TryParse(token, out var date))
                dates.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var normalized = TextNormalizer.NormalizeIdentifier(token);
            if (normalized.Length >= 4 && normalized.Any(char.IsDigit) && !AmountLike().IsMatch(token))
            {
                exact.Add(normalized);
                if (normalized.Length >= 5) like.Add("%" + normalized + "%");
            }
        }
        return new IdentifierQuery([.. exact], [.. like], [.. amounts], [.. dates]);
    }

    /// <summary>
    /// Kennungen ausgeschlossener Begriffe: nur der ganze Begriff und nur exakt (keine Teilstücke, kein Teiltreffer) –
    /// ein Ausschluss soll nie Dokumente ausblenden, die mit dem Begriff nichts zu tun haben.
    /// </summary>
    public static IdentifierQuery ForExclusion(IEnumerable<string> excludedRawTerms)
    {
        var exact = new HashSet<string>();
        var amounts = new HashSet<string>();
        var dates = new HashSet<string>();
        foreach (var raw in excludedRawTerms)
        {
            var token = raw.Trim().Trim(',', ';', '(', ')', '<', '>');
            if (token.Length == 0) continue;
            var address = token.TrimEnd('.');
            if (IdentifierExtractor.IsEmailAddress(address))
            {
                exact.Add(address.ToLowerInvariant());
                continue;
            }
            if (AmountLike().IsMatch(token) && AmountParser.TryParse(token, out var amount))
                amounts.Add(Math.Abs(amount).ToString("0.00", CultureInfo.InvariantCulture));
            else if (GermanDateParser.TryParse(token, out var date))
                dates.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            else
            {
                var normalized = TextNormalizer.NormalizeIdentifier(token);
                if (normalized.Length >= 4 && normalized.Any(char.IsDigit)) exact.Add(normalized);
            }
        }
        return new IdentifierQuery([.. exact], [], [.. amounts], [.. dates]);
    }

    [GeneratedRegex(@"^(\d{1,3}(\.\d{3})+,\d{2}|\d+,\d{2}|\d+\.\d{2})(€|eur)?$|^\d+([.,]\d{2})?(€|eur)$", RegexOptions.IgnoreCase)]
    private static partial Regex AmountLike();
}
