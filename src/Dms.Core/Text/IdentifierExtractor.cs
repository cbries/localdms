using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Dms.Core.Domain;

namespace Dms.Core.Text;

public sealed record ExtractedIdentifier(IdentifierKind Kind, string Value, string NormalizedValue, int PageNumber, int Index);

/// <summary>
/// Extrahiert strukturierte Kennungen deterministisch aus dem Text (unabhängig von KI):
/// IBAN (mit Prüfsumme, OCR-tolerant), beschriftete Rechnungs-/Vertrags-/Kunden-/Steuernummern, E-Mail-Adressen,
/// Beträge, Datumsangaben und sonstige Codes (z. B. Aktenzeichen, Bestellnummern).
/// Die Ergebnisse werden für die exakte Suche indexiert.
/// </summary>
public static partial class IdentifierExtractor
{
    public const int MaxPerPage = 400;

    public static IReadOnlyList<ExtractedIdentifier> Extract(IEnumerable<PageText> pages)
    {
        var result = new List<ExtractedIdentifier>();
        var seen = new HashSet<(IdentifierKind, string)>();
        foreach (var page in pages)
        {
            var count = 0;
            foreach (var id in ExtractFromPage(page.Text, page.PageNumber))
            {
                if (!seen.Add((id.Kind, id.NormalizedValue))) continue;
                result.Add(id);
                if (++count >= MaxPerPage) break;
            }
        }
        return result;
    }

    public static IEnumerable<ExtractedIdentifier> ExtractFromPage(string? text, int page)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;

        foreach (var (iban, index, _) in FindIbans(text))
            yield return new(IdentifierKind.Iban, FormatIban(iban), iban, page, index);

        foreach (var (kind, regex) in LabelledPatterns)
        {
            foreach (Match m in regex.Matches(text))
            {
                var value = m.Groups["v"].Value.Trim().TrimEnd('.', ',', ';', ':');
                var normalized = TextNormalizer.NormalizeIdentifier(value);
                if (normalized.Length < 3 || normalized.Length > 40 || !normalized.Any(char.IsDigit)) continue;
                yield return new(kind, value, normalized, page, m.Groups["v"].Index);
            }
        }

        foreach (Match m in EmailPattern().Matches(text))
            yield return new(IdentifierKind.Email, m.Value, m.Value.ToLowerInvariant(), page, m.Index);

        foreach (var amount in AmountParser.FindAmounts(text))
        {
            if (amount.Value == 0) continue;
            yield return new(IdentifierKind.Amount, amount.Text.Trim(), Math.Abs(amount.Value).ToString("0.00", CultureInfo.InvariantCulture), page, amount.Index);
        }

        foreach (var date in GermanDateParser.FindDates(text))
            yield return new(IdentifierKind.Date, date.Text, date.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), page, date.Index);

        foreach (Match m in CodePattern().Matches(text))
        {
            var value = m.Value.Trim('.', ',', ';', ':', '-', '/');
            var normalized = TextNormalizer.NormalizeIdentifier(value);
            if (normalized.Length is < 5 or > 40) continue;
            var digits = normalized.Count(char.IsDigit);
            if (digits < 3) continue; // reine Wörter sind keine Codes
            if (digits == normalized.Length && normalized.Length is 4 or 5 or 8) continue; // Jahreszahlen, PLZ, Datumsziffern
            yield return new(IdentifierKind.Code, value, normalized, page, m.Index);
        }
    }

    /// <summary>Gültige IBANs im Text (normalisiert, ggf. per <see cref="RepairIban"/> korrigiert) mit Fundstelle.</summary>
    public static IEnumerable<(string Iban, int Index, int Length)> FindIbans(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var m = IbanPattern().Match(text);
        while (m.Success)
        {
            var iban = RepairIban(TextNormalizer.NormalizeIdentifier(m.Value));
            if (iban is not null)
            {
                yield return (iban, m.Index, m.Length);
                m = m.NextMatch();
            }
            else m = IbanPattern().Match(text, m.Index + 1); // ein vorangestelltes Wort wie „SOLL“ darf die echte IBAN nicht verdecken
        }
    }

    /// <summary>
    /// Liefert die gültige IBAN zu einer normalisierten Fundstelle oder null. Typische Lesefehler der Texterkennung
    /// (O→0, I→1, S→5, B→8 …) werden nur dort korrigiert, wo zwingend Ziffern stehen (Prüfziffern; Kontoteil bei Ländern
    /// mit rein numerischem Kontoteil wie DE/AT), höchstens <see cref="MaxIbanCorrections"/> Zeichen und nur, wenn die
    /// Prüfsumme danach stimmt – es wird also nichts geraten.
    /// </summary>
    public static string? RepairIban(string normalized)
    {
        if (IsValidIban(normalized)) return normalized;
        if (normalized.Length is < 15 or > 34 || !char.IsAsciiLetterUpper(normalized[0]) || !char.IsAsciiLetterUpper(normalized[1])) return null;
        var numericAccount = NumericAccountCountries.Contains(normalized[..2]);
        var chars = normalized.ToCharArray();
        var corrections = 0;
        for (var i = 2; i < chars.Length && (i < 4 || numericAccount); i++)
        {
            if (char.IsAsciiDigit(chars[i])) continue;
            if (!OcrDigitConfusions.TryGetValue(chars[i], out var digit) || ++corrections > MaxIbanCorrections) return null;
            chars[i] = digit;
        }
        var repaired = new string(chars);
        return corrections > 0 && IsValidIban(repaired) ? repaired : null;
    }

    public const int MaxIbanCorrections = 2;

    private static readonly FrozenDictionary<char, char> OcrDigitConfusions = new Dictionary<char, char>
    {
        ['O'] = '0', ['Q'] = '0', ['D'] = '0', ['I'] = '1', ['L'] = '1', ['Z'] = '2', ['S'] = '5', ['G'] = '6', ['B'] = '8',
    }.ToFrozenDictionary();

    // Länder, deren Kontoteil (BBAN) nur aus Ziffern besteht.
    private static readonly FrozenSet<string> NumericAccountCountries =
        new[] { "AT", "BE", "CZ", "DE", "DK", "EE", "ES", "FI", "HR", "HU", "LT", "PL", "PT", "SE", "SI", "SK" }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsValidIban(string iban)
    {
        iban = TextNormalizer.NormalizeIdentifier(iban);
        if (iban.Length is < 15 or > 34) return false;
        if (!char.IsAsciiLetterUpper(iban[0]) || !char.IsAsciiLetterUpper(iban[1]) || !char.IsAsciiDigit(iban[2]) || !char.IsAsciiDigit(iban[3])) return false;
        if (iban.StartsWith("DE", StringComparison.Ordinal) && iban.Length != 22) return false;
        var rearranged = iban[4..] + iban[..4];
        var digits = new System.Text.StringBuilder(rearranged.Length * 2);
        foreach (var c in rearranged)
        {
            if (char.IsAsciiDigit(c)) digits.Append(c);
            else if (char.IsAsciiLetterUpper(c)) digits.Append((c - 'A' + 10).ToString(CultureInfo.InvariantCulture));
            else return false;
        }
        return BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture) % 97 == 1;
    }

    public static string FormatIban(string iban)
    {
        iban = TextNormalizer.NormalizeIdentifier(iban);
        return string.Join(' ', Enumerable.Range(0, (iban.Length + 3) / 4).Select(i => iban.Substring(i * 4, Math.Min(4, iban.Length - i * 4))));
    }

    /// <summary>Gibt zurück, ob ein Suchbegriff wie eine Kennung aussieht (Ziffern enthalten, keine Leerzeichen).</summary>
    public static bool LooksLikeIdentifier(string term)
    {
        var normalized = TextNormalizer.NormalizeIdentifier(term);
        return normalized.Length >= 4 && normalized.Count(char.IsDigit) >= 3;
    }

    private static readonly (IdentifierKind Kind, Regex Regex)[] LabelledPatterns =
    [
        (IdentifierKind.InvoiceNumber, InvoiceNumberPattern()),
        (IdentifierKind.ContractNumber, ContractNumberPattern()),
        (IdentifierKind.CustomerNumber, CustomerNumberPattern()),
        (IdentifierKind.TaxNumber, TaxNumberPattern()),
    ];

    private const string Value = @"[:#.\s]*(?:Nr\.?|Nummer|No\.?)?[:#.\s]*(?<v>[A-Z0-9][A-Z0-9\-/._]{2,38}[A-Z0-9])";

    // Prüfziffern auch mit typischen OCR-Verwechslungen (z. B. „DEO2“), die RepairIban dann korrigiert oder verwirft.
    [GeneratedRegex(@"\b[A-Z]{2}[0-9OQDILZSGB]{2}(?:[ \u00A0]?[A-Z0-9]{4}){2,7}(?:[ \u00A0]?[A-Z0-9]{1,4})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IbanPattern();
    [GeneratedRegex(@"\b(?:Rechnungs(?:-|\s)?(?:nummer|nr)|Rechnung\s+Nr|Beleg(?:-|\s)?(?:nummer|nr)|Invoice\s+(?:number|no)|Rg\.?\s?-?Nr)" + Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InvoiceNumberPattern();
    [GeneratedRegex(@"\b(?:Vertrags(?:-|\s)?(?:nummer|nr|konto)|Versicherungs(?:schein)?(?:-|\s)?(?:nummer|nr)|Police(?:n)?(?:-|\s)?(?:nummer|nr)|Contract\s+(?:number|no)|Policy\s+(?:number|no))" + Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContractNumberPattern();
    [GeneratedRegex(@"\b(?:Kunden(?:-|\s)?(?:nummer|nr)|Kd\.?\s?-?Nr|Mitglieds(?:-|\s)?(?:nummer|nr)|Customer\s+(?:number|no|id)|Konto(?:-|\s)?(?:nummer|nr))" + Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CustomerNumberPattern();
    [GeneratedRegex(@"\b(?:Steuer(?:-|\s)?(?:nummer|nr)|St\.?-?Nr|Steuer-?ID|Steuerliche\s+Identifikationsnummer|Identifikationsnummer|USt-?Id(?:Nr)?)" + Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaxNumberPattern();
    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,190}\.[A-Za-z]{2,24}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    /// <summary>Prüft, ob der gesamte Wert eine E-Mail-Adresse im Sinne der Extraktion ist (für die Suche nach Adressen).</summary>
    public static bool IsEmailAddress(string value) => EmailPattern().Match(value) is { Success: true } m && m.Length == value.Length;
    [GeneratedRegex(@"(?<![\w-])[A-Za-z0-9]*\d[A-Za-z0-9]*(?:[-/][A-Za-z0-9]+){0,4}(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}
