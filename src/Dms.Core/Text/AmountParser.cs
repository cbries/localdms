using System.Globalization;
using System.Text.RegularExpressions;

namespace Dms.Core.Text;

public sealed record AmountMatch(decimal Value, string? Currency, int Index, int Length, string Text);

/// <summary>Erkennt Geldbeträge in deutscher (1.234,56) und englischer (1,234.56) Schreibweise.</summary>
public static partial class AmountParser
{
    public static bool TryParse(string? value, out decimal amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim().Replace("€", "", StringComparison.Ordinal).Replace("EUR", "", StringComparison.OrdinalIgnoreCase)
            .Replace("$", "", StringComparison.Ordinal).Replace("USD", "", StringComparison.OrdinalIgnoreCase)
            .Replace("CHF", "", StringComparison.OrdinalIgnoreCase).Replace(" ", "", StringComparison.Ordinal)
            .Replace("\u00A0", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal).Trim();
        if (s.EndsWith(",-", StringComparison.Ordinal) || s.EndsWith(",–", StringComparison.Ordinal)) s = s[..^2];
        var negative = s.StartsWith('-') || s.EndsWith('-');
        s = s.Trim('-', '+');
        if (s.Length == 0) return false;

        var lastComma = s.LastIndexOf(',');
        var lastDot = s.LastIndexOf('.');
        string normalized;
        if (lastComma > lastDot)
        {
            // Deutsch: Punkt = Tausender, Komma = Dezimal
            normalized = s.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        }
        else if (lastDot > lastComma)
        {
            var decimals = s.Length - lastDot - 1;
            if (lastComma < 0 && decimals == 3 && s.Count(c => c == '.') >= 1 && !s.Contains(',', StringComparison.Ordinal))
                normalized = s.Replace(".", "", StringComparison.Ordinal); // 1.234 -> Tausender (deutsch)
            else
                normalized = s.Replace(",", "", StringComparison.Ordinal);
        }
        else normalized = s;

        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)) return false;
        if (negative) amount = -amount;
        return true;
    }

    /// <summary>Findet Beträge mit Währungsangabe oder typischer Dezimalschreibweise.</summary>
    public static IEnumerable<AmountMatch> FindAmounts(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match m in AmountPattern().Matches(text))
        {
            var number = m.Groups["num"].Value;
            if (!TryParse(number, out var value)) continue;
            var currency = (m.Groups["pre"].Success ? m.Groups["pre"].Value : m.Groups["post"].Value) switch
            {
                "€" or "EUR" or "Euro" or "eur" => "EUR",
                "$" or "USD" => "USD",
                "CHF" => "CHF",
                "£" or "GBP" => "GBP",
                _ => null,
            };
            yield return new AmountMatch(value, currency, m.Index, m.Length, m.Value);
        }
    }

    public static bool ContainsAmount(string? text, decimal amount) =>
        FindAmounts(text).Any(a => Math.Abs(a.Value) == Math.Abs(amount));

    [GeneratedRegex(@"(?:(?<pre>€|EUR|\$|USD|CHF|£|GBP)\s?)?(?<!\d[.,]?)(?<num>-?\d{1,3}(?:[.\s'\u00A0]\d{3})*(?:,\d{2})|-?\d{1,3}(?:,\d{3})*(?:\.\d{2})|-?\d+(?:[.,]\d{2}))(?![\d.,]*\d)(?:\s?(?<post>€|EUR|Euro|eur|\$|USD|CHF|£|GBP))?", RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();
}
