using System.Globalization;
using System.Text.RegularExpressions;
using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.Core.Ai;

public sealed record ValidatedField(string Key, string Value, EvidenceStatus Status, int? Page, string? Evidence, string? Note = null);

public sealed class ValidatedClassification
{
    public string? Title { get; set; }
    public string DocumentTypeKey { get; set; } = Catalog.FallbackDocumentTypeKey;
    public string CategoryKey { get; set; } = Catalog.FallbackCategoryKey;
    public string? CategorySuggestion { get; set; }
    public string? Correspondent { get; set; }
    public string? Recipient { get; set; }
    public DateOnly? DocumentDate { get; set; }
    public decimal? AmountGross { get; set; }
    public string? Currency { get; set; }
    public string? Summary { get; set; }
    public List<string> Tags { get; } = [];
    public bool TaxRelevant { get; set; }
    public string? TaxCategoryKey { get; set; }
    public string? TaxReason { get; set; }
    public int? TaxYear { get; set; }
    public double Confidence { get; set; }
    public List<ValidatedField> Fields { get; } = [];
    public HashSet<string> RejectedKeys { get; } = [];
    public List<string> Warnings { get; } = [];
    public bool NeedsReview { get; set; }

    public string? Value(string key) => Fields.FirstOrDefault(f => f.Key == key && f.Status != EvidenceStatus.Rejected)?.Value;
}

public sealed record ValidationContext(
    IReadOnlyList<PageText> Pages,
    IReadOnlyList<CatalogEntry> DocumentTypes,
    IReadOnlyList<CatalogEntry> Categories,
    IReadOnlyList<CatalogEntry> TaxCategories,
    DateOnly Today,
    double ReviewThreshold = 0.6);

/// <summary>
/// Prüft KI-Ergebnisse deterministisch gegen den Dokumenttext. Werte ohne Belegstelle (Kennungen, Beträge, Daten)
/// werden verworfen; unsichere Angaben werden markiert. Es werden keine Werte erfunden oder ergänzt.
/// </summary>
public static partial class ClassificationValidator
{
    public static ValidatedClassification Validate(ClassificationResult raw, ValidationContext ctx)
    {
        var result = new ValidatedClassification();
        var pages = ctx.Pages;
        var uncertain = new HashSet<string>(raw.UncertainFields ?? [], StringComparer.OrdinalIgnoreCase);
        var allText = string.Join("\n", pages.Select(p => p.Text));

        // Titel
        var title = CleanString(raw.Title, 200);
        if (title is not null)
        {
            title = FileExtension().Replace(title, string.Empty).Trim();
            result.Title = title.Length > 0 && HasTextAnchor(title, allText) ? title : null;
            if (result.Title is not null) result.Fields.Add(new(FieldKeys.Title, result.Title, EvidenceStatus.Unverified, null, null, "KI-Formulierung; inhaltlich nicht automatisch geprüft."));
            else if (title.Length > 0)
            {
                result.RejectedKeys.Add(FieldKeys.Title);
                result.Warnings.Add("Der vorgeschlagene Titel hat keinen erkennbaren Bezug zum Dokumenttext und wurde nicht übernommen.");
            }
        }

        // Typ und Kategorie (nur erlaubte Werte)
        var type = Resolve(raw.DocumentType, ctx.DocumentTypes);
        if (type is null)
        {
            result.DocumentTypeKey = Catalog.FallbackDocumentTypeKey;
            if (!string.IsNullOrWhiteSpace(raw.DocumentType)) result.Warnings.Add($"Unbekannter Dokumenttyp \"{raw.DocumentType}\" – \"Sonstiges\" verwendet.");
        }
        else result.DocumentTypeKey = type.Key;
        result.Fields.Add(new(FieldKeys.DocumentType, result.DocumentTypeKey, EvidenceStatus.Verified, null, null));

        var category = Resolve(raw.Category, ctx.Categories);
        result.CategoryKey = category?.Key ?? Catalog.FallbackCategoryKey;
        if (category is null && !string.IsNullOrWhiteSpace(raw.Category))
            result.Warnings.Add($"Unbekannte Kategorie \"{raw.Category}\" – \"Sonstiges\" verwendet.");
        result.Fields.Add(new(FieldKeys.Category, result.CategoryKey, EvidenceStatus.Verified, null, null));
        result.CategorySuggestion = CleanString(raw.CategorySuggestion, 60);

        // Personen/Organisationen: Belegstelle suchen, ohne Beleg als unsicher markieren.
        result.Correspondent = AddName(result, FieldKeys.Correspondent, raw.Correspondent, pages, uncertain);
        result.Recipient = AddName(result, FieldKeys.Recipient, raw.Recipient, pages, uncertain);
        AddName(result, FieldKeys.PropertyReference, raw.PropertyReference, pages, uncertain);
        AddName(result, FieldKeys.PersonReference, raw.PersonReference, pages, uncertain);

        // Datumswerte
        var isInvoice = result.DocumentTypeKey is "rechnung" or "handwerkerrechnung" or "nebenkostenabrechnung" or "gutschrift"
            || result.CategoryKey == "rechnungen" || (result.Title?.Contains("Rechnung", StringComparison.OrdinalIgnoreCase) ?? false);
        var invoiceDate = AddDate(result, FieldKeys.InvoiceDate, raw.InvoiceDate, pages, ctx.Today, allowFuture: false, uncertain);
        var documentDate = AddDate(result, FieldKeys.DocumentDate, raw.DocumentDate, pages, ctx.Today, allowFuture: !IsPastEvent(result), uncertain);
        if (isInvoice)
        {
            var (labelled, kind, ambiguous) = GermanDateParser.FindInvoiceDate(allText);
            if (labelled is not null && labelled != documentDate)
            {
                ReplaceField(result, FieldKeys.DocumentDate, labelled.Value, pages, $"Datum aus Feld \"{kind}\" übernommen.");
                documentDate = labelled;
            }
            else if (ambiguous)
            {
                result.Warnings.Add($"{kind} ist nicht eindeutig lesbar – bitte prüfen.");
            }
            documentDate ??= invoiceDate;
        }
        result.DocumentDate = documentDate ?? invoiceDate;
        AddDate(result, FieldKeys.ServiceDate, raw.ServiceDate, pages, ctx.Today, allowFuture: false, uncertain);
        AddDate(result, FieldKeys.DueDate, raw.DueDate, pages, ctx.Today, allowFuture: true, uncertain);
        AddDate(result, FieldKeys.PaymentDate, raw.PaymentDate, pages, ctx.Today, allowFuture: false, uncertain);
        AddDate(result, FieldKeys.ContractEnd, raw.ContractEnd, pages, ctx.Today, allowFuture: true, uncertain);
        var period = CleanString(raw.ServicePeriod, 120);
        if (period is not null)
        {
            var dates = GermanDateParser.FindDates(period).Select(d => d.Date).ToList();
            var verified = dates.Count > 0 && dates.All(d => EvidenceLocator.FindDate(pages, d) is not null);
            var ev = dates.Count > 0 ? EvidenceLocator.FindDate(pages, dates[0]) : EvidenceLocator.FindText(pages, period);
            result.Fields.Add(new(FieldKeys.ServicePeriod, period, verified || ev is not null ? EvidenceStatus.Verified : EvidenceStatus.Unverified, ev?.PageNumber, ev?.Snippet));
        }

        // Kennungen: müssen exakt im Text vorkommen.
        AddIdentifier(result, FieldKeys.InvoiceNumber, raw.InvoiceNumber, pages);
        AddIdentifier(result, FieldKeys.ContractNumber, raw.ContractNumber, pages);
        AddIdentifier(result, FieldKeys.CustomerNumber, raw.CustomerNumber, pages);
        var iban = CleanString(raw.Iban, 50);
        if (iban is not null)
        {
            var normalized = TextNormalizer.NormalizeIdentifier(iban);
            var valid = IdentifierExtractor.RepairIban(normalized);
            // Wörtlich im Text – oder dort nur mit einem OCR-Lesefehler, den die Kennungserkennung korrigiert („DEO2“ statt „DE02“).
            var ev = valid is null ? null : EvidenceLocator.FindText(pages, normalized, identifierMode: true) ?? EvidenceLocator.FindIban(pages, valid);
            if (valid is null)
                result.Warnings.Add("Die vorgeschlagene IBAN ist ungültig (Prüfsumme) und wurde verworfen.");
            else if (ev is null)
                result.Warnings.Add("Die vorgeschlagene IBAN steht nicht im Text und wurde verworfen.");
            else
                result.Fields.Add(new(FieldKeys.Iban, IdentifierExtractor.FormatIban(valid), EvidenceStatus.Verified, ev.PageNumber, ev.Snippet));
        }

        // Beträge: müssen im Text belegt sein (keine erfundenen Zahlungsinformationen).
        result.AmountGross = AddAmount(result, FieldKeys.AmountGross, raw.AmountGross, pages);
        AddAmount(result, FieldKeys.AmountNet, raw.AmountNet, pages);
        AddAmount(result, FieldKeys.AmountTax, raw.AmountTax, pages);
        AddAmount(result, FieldKeys.AmountPaid, raw.AmountPaid, pages);
        AddAmount(result, FieldKeys.LaborCosts, raw.LaborCosts, pages);
        AddAmount(result, FieldKeys.MaterialCosts, raw.MaterialCosts, pages);

        var currency = CleanString(raw.Currency, 8)?.ToUpperInvariant();
        if (currency is "€" or "EURO") currency = "EUR";
        if (currency is not null && !CurrencyCode().IsMatch(currency)) currency = null;
        if (currency is null && result.Fields.Any(f => FieldKeys.AmountFields.Contains(f.Key)))
            currency = allText.Contains('€') || allText.Contains("EUR", StringComparison.OrdinalIgnoreCase) ? "EUR" : null;
        result.Currency = currency;
        if (currency is not null) result.Fields.Add(new(FieldKeys.Currency, currency, EvidenceStatus.Verified, null, null));

        // Tags und Zusammenfassung
        foreach (var tag in (raw.Tags ?? []).Select(t => CleanString(t, 40)).OfType<string>())
        {
            var normalizedTag = char.ToUpper(tag[0], CultureInfo.GetCultureInfo("de-DE")) + tag[1..];
            if (result.Tags.Any(t => TextNormalizer.NameKey(t) == TextNormalizer.NameKey(normalizedTag))) continue;
            if (!HasTextAnchor(normalizedTag, allText))
            {
                result.Warnings.Add($"Das Schlagwort \"{normalizedTag}\" hat keinen erkennbaren Bezug zum Dokumenttext und wurde nicht übernommen.");
                continue;
            }
            result.Tags.Add(normalizedTag);
            if (result.Tags.Count >= 6) break;
        }
        if (result.Tags.Count > 0) result.Fields.Add(new(FieldKeys.Tags, string.Join(", ", result.Tags), EvidenceStatus.Unverified, null, null, "KI-Schlagwörter; inhaltlich nicht automatisch geprüft."));
        result.Summary = CleanString(raw.Summary, 1200);
        if (result.Summary is not null && !HasTextAnchor(result.Summary, allText))
        {
            result.Warnings.Add("Die vorgeschlagene Zusammenfassung hat keinen erkennbaren Bezug zum Dokumenttext und wurde nicht übernommen.");
            result.RejectedKeys.Add(FieldKeys.Summary);
            result.Summary = null;
        }
        if (result.Summary is not null) result.Fields.Add(new(FieldKeys.Summary, result.Summary, EvidenceStatus.Unverified, null, null, "KI-Zusammenfassung; inhaltlich nicht automatisch geprüft."));

        // Steuern (nur Hinweis – keine steuerliche Beurteilung)
        var taxCategory = raw.TaxCategory is null or ClassificationSchema.NoTaxCategory ? null : Resolve(raw.TaxCategory, ctx.TaxCategories);
        result.TaxRelevant = raw.TaxRelevant == true || taxCategory is not null;
        if (result.TaxRelevant)
        {
            result.TaxCategoryKey = taxCategory?.Key ?? "sonstige";
            result.TaxReason = CleanString(raw.TaxReason, 500);
            var year = raw.TaxYear;
            if (year is null || year < 1990 || year > ctx.Today.Year + 1)
                year = (result.Fields.FirstOrDefault(f => f.Key == FieldKeys.PaymentDate && f.Status == EvidenceStatus.Verified) is { } pay
                        ? DateOnly.ParseExact(pay.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture).Year
                        : result.DocumentDate?.Year);
            result.TaxYear = year;
            result.Fields.Add(new(FieldKeys.TaxRelevant, "true", EvidenceStatus.Unverified, null, null, "Potenziell steuerrelevant – keine steuerliche Beurteilung."));
            result.Fields.Add(new(FieldKeys.TaxCategory, result.TaxCategoryKey, EvidenceStatus.Unverified, null, null));
            if (result.TaxReason is not null) result.Fields.Add(new(FieldKeys.TaxReason, result.TaxReason, EvidenceStatus.Unverified, null, null));
            if (year is not null) result.Fields.Add(new(FieldKeys.TaxYear, year.Value.ToString(CultureInfo.InvariantCulture), EvidenceStatus.Unverified, null, null));
        }

        result.Confidence = Math.Clamp(raw.Confidence ?? 0.5, 0, 1);
        result.NeedsReview = result.Confidence < ctx.ReviewThreshold
            || uncertain.Count > 0
            || result.Warnings.Count > 0
            || result.Fields.Any(f => f.Status == EvidenceStatus.Unverified && f.Key is FieldKeys.Correspondent);
        return result;
    }

    private static bool IsPastEvent(ValidatedClassification result) =>
        result.DocumentTypeKey is "kaufbeleg" or "garantiebeleg" or "rechnung" or "handwerkerrechnung" or "kontoauszug" or "gehaltsabrechnung"
        || result.CategoryKey == "quittungen"
        || (result.Title is not null && PastEventTitle().IsMatch(result.Title));

    private static CatalogEntry? Resolve(string? value, IReadOnlyList<CatalogEntry> entries)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return entries.FirstOrDefault(e => string.Equals(e.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => string.Equals(e.Key, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => TextNormalizer.NameKey(e.Name) == TextNormalizer.NameKey(trimmed));
    }

    private static string? CleanString(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = Whitespace().Replace(value, " ").Trim().Trim('"', '\'');
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed is "-" or "n/a" or "unbekannt" or "keine" or "none") return null;
        return trimmed.Length > max ? trimmed[..max].TrimEnd() : trimmed;
    }

    private static string? AddName(ValidatedClassification result, string key, string? raw, IReadOnlyList<PageText> pages, HashSet<string> uncertain)
    {
        var value = CleanString(raw, 200);
        if (value is null) return null;
        var ev = EvidenceLocator.FindText(pages, value);
        if (ev is null)
        {
            result.RejectedKeys.Add(key);
            result.Warnings.Add($"{FieldKeys.Label(key)} \"{value}\" steht nicht im Text und wurde nicht übernommen.");
            return null;
        }
        var status = uncertain.Contains(key) ? EvidenceStatus.Unverified : EvidenceStatus.Verified;
        result.Fields.Add(new(key, value, status, ev.PageNumber, ev.Snippet));
        return value;
    }

    private static bool HasTextAnchor(string value, string text)
    {
        var source = TextNormalizer.FoldGerman(text).ToLowerInvariant();
        var words = TextWords().Matches(TextNormalizer.FoldGerman(value).ToLowerInvariant())
            .Select(m => m.Value)
            .Where(word => word.Length >= 3 && !CommonWords.Contains(word))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return words.Count > 0 && words.Count(word => source.Contains(word, StringComparison.Ordinal)) * 2 >= words.Count;
    }

    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "aber", "auch", "dabei", "dass", "diese", "dieser", "dieses", "eine", "einem", "einen", "einer", "eines",
        "sind", "ueber", "unter", "wird", "wurde", "werden", "sowie", "durch", "nach", "fuer", "dokument", "datei",
        "und", "der", "die", "das", "mit", "den", "des", "von", "ist", "ein", "zum", "zur", "aus", "the", "and", "for", "this", "that", "with", "from",
    };

    private static DateOnly? AddDate(ValidatedClassification result, string key, string? raw, IReadOnlyList<PageText> pages, DateOnly today, bool allowFuture, HashSet<string> uncertain)
    {
        var value = CleanString(raw, 40);
        if (value is null) return null;
        if (!GermanDateParser.TryParse(value, out var date))
        {
            result.Warnings.Add($"{FieldKeys.Label(key)}: ungültiges Datum \"{value}\" verworfen.");
            return null;
        }
        var ev = EvidenceLocator.FindDate(pages, date);
        if (ev is null)
        {
            result.Warnings.Add($"{FieldKeys.Label(key)} {date:dd.MM.yyyy} ist im Text nicht belegt und wurde verworfen.");
            return null;
        }
        if (!allowFuture && date > today)
        {
            result.Warnings.Add($"{FieldKeys.Label(key)} {date:dd.MM.yyyy} liegt in der Zukunft und wurde verworfen – bitte prüfen.");
            return null;
        }
        var status = uncertain.Contains(key) ? EvidenceStatus.Unverified : EvidenceStatus.Verified;
        result.Fields.Add(new(key, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), status, ev.PageNumber, ev.Snippet));
        return date;
    }

    private static void ReplaceField(ValidatedClassification result, string key, DateOnly date, IReadOnlyList<PageText> pages, string note)
    {
        result.Fields.RemoveAll(f => f.Key == key);
        var ev = EvidenceLocator.FindDate(pages, date);
        result.Fields.Add(new(key, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), EvidenceStatus.Verified, ev?.PageNumber, ev?.Snippet, note));
    }

    private static void AddIdentifier(ValidatedClassification result, string key, string? raw, IReadOnlyList<PageText> pages)
    {
        var value = CleanString(raw, 60);
        if (value is null) return;
        var ev = EvidenceLocator.FindText(pages, value, identifierMode: true);
        if (ev is null)
        {
            result.Warnings.Add($"{FieldKeys.Label(key)} \"{value}\" steht nicht im Text und wurde verworfen.");
            return;
        }
        result.Fields.Add(new(key, value, EvidenceStatus.Verified, ev.PageNumber, ev.Snippet));
    }

    private static decimal? AddAmount(ValidatedClassification result, string key, decimal? raw, IReadOnlyList<PageText> pages)
    {
        if (raw is null) return null;
        var amount = Math.Round(raw.Value, 2);
        if (amount == 0) return null;
        var ev = EvidenceLocator.FindAmount(pages, amount);
        if (ev is null)
        {
            result.Warnings.Add($"{FieldKeys.Label(key)} {amount.ToString("N2", CultureInfo.GetCultureInfo("de-DE"))} ist im Text nicht belegt und wurde verworfen.");
            return null;
        }
        result.Fields.Add(new(key, amount.ToString("0.00", CultureInfo.InvariantCulture), EvidenceStatus.Verified, ev.PageNumber, ev.Snippet));
        return amount;
    }

    [GeneratedRegex(@"\.(pdf|docx?|xlsx?|pptx?|odt|ods|jpe?g|png|tiff?|txt|eml|msg)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExtension();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex TextWords();
    [GeneratedRegex(@"^[A-Z]{3}$")]
    private static partial Regex CurrencyCode();
    [GeneratedRegex(@"\b(?:Geburt(?:snachweis|surkunde|sbescheinigung|sanzeige)?|Quittung|Kassenbon|Kaufbeleg)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PastEventTitle();
}
