using System.Globalization;
using System.Text.RegularExpressions;

namespace Dms.Core.Text;

public sealed record DateMatch(DateOnly Date, int Index, int Length, string Text);

/// <summary>
/// Datumserkennung für deutsche und englische Dokumente (übernommen und erweitert aus dem Referenzprojekt analyseDocs).
/// Zweistellige Jahre werden bis 2049 dem 21. Jahrhundert zugeordnet.
/// </summary>
public static partial class GermanDateParser
{
    private static readonly CultureInfo DateCulture = CreateCulture("de-DE");
    private static readonly CultureInfo EnglishCulture = CreateCulture("en-US");

    private static readonly string[] Formats =
    [
        "d.M.yyyy", "d/M/yyyy", "d-M-yyyy", "yyyy-M-d", "yyyy/M/d", "yyyy.M.d",
        "d.M.yy", "d/M/yy", "d-M-yy", "d. MMMM yyyy", "d.MMMM yyyy", "d. MMM yyyy", "d. MMM. yyyy", "d MMMM yyyy", "MMMM yyyy",
    ];

    private static readonly string[] EnglishFormats = ["MMMM d, yyyy", "MMM d, yyyy", "d MMMM yyyy", "d MMM yyyy"];

    private static CultureInfo CreateCulture(string name)
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(name).Clone();
        culture.DateTimeFormat.Calendar.TwoDigitYearMax = 2049;
        return culture;
    }

    public static bool TryParse(string? value, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return Plausible(date);
        var candidate = HasLetters().IsMatch(trimmed) ? Whitespace().Replace(trimmed, " ") : Whitespace().Replace(trimmed, "");
        if (DateOnly.TryParseExact(candidate, Formats, DateCulture, DateTimeStyles.None, out date)) return Plausible(date);
        if (DateOnly.TryParseExact(candidate, EnglishFormats, EnglishCulture, DateTimeStyles.None, out date)) return Plausible(date);
        return false;
    }

    private static bool Plausible(DateOnly date) => date.Year is >= 1900 and <= 2100;

    /// <summary>Findet alle Datumsangaben im Text inklusive Position (für Belegstellen).</summary>
    public static IEnumerable<DateMatch> FindDates(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match match in DatePattern().Matches(text))
        {
            if (TryParse(match.Value, out var date))
                yield return new DateMatch(date, match.Index, match.Length, match.Value);
        }
    }

    public static bool ContainsDate(string? text, DateOnly date) => FindDates(text).Any(d => d.Date == date);

    /// <summary>
    /// Ermittelt das Rechnungsdatum anhand beschrifteter Felder in der Reihenfolge
    /// Rechnungsdatum → Bestelldatum → Lieferdatum → Versanddatum. Fälligkeitsdaten werden nie verwendet.
    /// </summary>
    public static (DateOnly? Date, string Kind, bool Ambiguous) FindInvoiceDate(string text)
    {
        var kinds = new (string Name, Regex Label)[]
        {
            ("Rechnungsdatum", InvoiceDateLabel()),
            ("Bestelldatum", OrderDateLabel()),
            ("Lieferdatum", DeliveryDateLabel()),
            ("Versanddatum", ShippingDateLabel()),
        };
        var lines = text.Split('\n');
        foreach (var (name, label) in kinds)
        {
            var dates = new HashSet<DateOnly>();
            var labelFound = false;
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in label.Matches(lines[i]))
                {
                    labelFound = true;
                    var value = lines[i][(match.Index + match.Length)..];
                    var nextLabel = AnyLabel().Match(value);
                    if (nextLabel.Success) value = value[..nextLabel.Index];
                    var found = FindDates(value).Select(d => d.Date).ToArray();
                    foreach (var d in found) dates.Add(d);
                    if (found.Length == 0 && !nextLabel.Success && i + 1 < lines.Length && LineIsDate().IsMatch(lines[i + 1]))
                        foreach (var d in FindDates(lines[i + 1])) dates.Add(d.Date);
                }
            }
            if (!labelFound) continue;
            if (dates.Count == 1) return (dates.Single(), name, false);
            if (dates.Count > 1) return (null, name, true);
        }
        return (null, string.Empty, false);
    }

    /// <summary>Erkennt eine Jahreszahl (1990–2100) in Suchanfragen wie "Rechnungen 2024".</summary>
    public static int? FindYear(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var match = YearPattern().Match(text);
        return match.Success ? int.Parse(match.Value, CultureInfo.InvariantCulture) : null;
    }

    private const string Months = "Januar|Jänner|Februar|März|Maerz|April|Mai|Juni|Juli|August|September|Oktober|November|Dezember|Jan|Feb|Mär|Apr|Jun|Jul|Aug|Sep|Sept|Okt|Nov|Dez|January|February|March|May|June|July|October|December|Mar|Oct|Dec";

    [GeneratedRegex(@"(?<!\d)(?:\d{1,2}\s*[./-]\s*\d{1,2}\s*[./-]\s*(?:\d{4}|\d{2})|\d{4}\s*[-/.]\s*\d{1,2}\s*[-/.]\s*\d{1,2}|\d{1,2}\.?\s*(?:" + Months + @")\.?\s+\d{4}|(?:" + Months + @")\s+\d{1,2},\s*\d{4})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^\s*(?:\d{1,2}\s*[./-]\s*\d{1,2}\s*[./-]\s*(?:\d{4}|\d{2})|\d{4}\s*[-/.]\s*\d{1,2}\s*[-/.]\s*\d{1,2}|\d{1,2}\.\s*(?:" + Months + @")\s+\d{4})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineIsDate();

    [GeneratedRegex(@"\b(?:Rechnungsdatum|Datum\s+der\s+Rechnung|Rechnung\s+vom|Invoice\s+date)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InvoiceDateLabel();
    [GeneratedRegex(@"\b(?:Bestelldatum|Datum\s+der\s+Bestellung|Order\s+date)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrderDateLabel();
    [GeneratedRegex(@"\b(?:Lieferdatum|Datum\s+der\s+Lieferung|Leistungsdatum|Delivery\s+date)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeliveryDateLabel();
    [GeneratedRegex(@"\b(?:Versanddatum|Datum\s+des\s+Versand(?:e)?s|Shipping\s+date)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShippingDateLabel();
    [GeneratedRegex(@"\b(?:Rechnungsdatum|Datum\s+der\s+Rechnung|Rechnung\s+vom|Bestelldatum|Datum\s+der\s+Bestellung|Lieferdatum|Datum\s+der\s+Lieferung|Leistungsdatum|Versanddatum|Datum\s+des\s+Versand(?:e)?s|Fälligkeitsdatum|fällig\s+am|zahlbar\s+bis|Due\s+date)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyLabel();
    [GeneratedRegex(@"[A-Za-zÄÖÜäöüß]")]
    private static partial Regex HasLetters();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
    [GeneratedRegex(@"(?<!\d)(?:19[9]\d|20\d{2}|2100)(?!\d)")]
    private static partial Regex YearPattern();
}
