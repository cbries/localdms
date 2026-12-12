using Dms.Core.Text;
namespace Dms.Core.Domain;

public sealed record CatalogEntry(string Key, string Name, string Icon, string Color, string? Description = null);

/// <summary>
/// Standardstammdaten, mit denen eine neue Installation befüllt wird. Benutzer können alle Einträge
/// in der Oberfläche umbenennen, ergänzen oder deaktivieren; der <see cref="CatalogEntry.Key"/> bleibt stabil.
/// </summary>
public static class Catalog
{
    public const string FallbackCategoryKey = "sonstiges";
    public const string FallbackDocumentTypeKey = "sonstiges";

    public static readonly IReadOnlyList<CatalogEntry> DocumentTypes =
    [
        new("rechnung", "Rechnung", "fa-file-invoice", "#2563eb"),
        new("gutschrift", "Gutschrift", "fa-rotate-left", "#0891b2"),
        new("vertrag", "Vertrag", "fa-file-signature", "#7c3aed"),
        new("versicherungspolice", "Versicherungspolice", "fa-shield-halved", "#0d9488"),
        new("kontoauszug", "Kontoauszug", "fa-building-columns", "#475569"),
        new("steuerbescheid", "Steuerbescheid", "fa-landmark", "#b45309"),
        new("gehaltsabrechnung", "Gehaltsabrechnung", "fa-money-check-dollar", "#15803d"),
        new("handwerkerrechnung", "Handwerkerrechnung", "fa-screwdriver-wrench", "#c2410c"),
        new("nebenkostenabrechnung", "Nebenkostenabrechnung", "fa-house-circle-check", "#a16207"),
        new("mietvertrag", "Mietvertrag", "fa-house-user", "#9333ea"),
        new("medizinisches-dokument", "Medizinisches Dokument", "fa-notes-medical", "#dc2626"),
        new("behoerdenschreiben", "Behördenschreiben", "fa-scale-balanced", "#4b5563"),
        new("kaufbeleg", "Kaufbeleg", "fa-receipt", "#0369a1"),
        new("garantiebeleg", "Garantiebeleg", "fa-certificate", "#65a30d"),
        new("schriftverkehr", "Schriftverkehr", "fa-envelope-open-text", "#64748b"),
        new(FallbackDocumentTypeKey, "Sonstiges", "fa-file", "#6b7280"),
    ];

    /// <summary>Kategorien des Referenzprojekts (analyseDocs), damit bestehende Archive nahtlos übernommen werden können.</summary>
    public static readonly IReadOnlyList<CatalogEntry> Categories =
    [
        new("rechnungen", "Rechnungen", "fa-file-invoice-dollar", "#2563eb"),
        new("quittungen", "Quittungen", "fa-receipt", "#0284c7"),
        new("kinder", "Kinder", "fa-children", "#db2777"),
        new("bank", "Bank", "fa-building-columns", "#475569"),
        new("versicherungen", "Versicherungen", "fa-shield-halved", "#0d9488"),
        new("gesundheit", "Gesundheit", "fa-heart-pulse", "#dc2626"),
        new("behoerden", "Behörden", "fa-landmark", "#4b5563"),
        new("vertraege", "Verträge", "fa-file-signature", "#7c3aed"),
        new("arbeit-und-gehalt", "Arbeit und Gehalt", "fa-briefcase", "#15803d"),
        new("finanzen-und-steuern", "Finanzen und Steuern", "fa-coins", "#b45309"),
        new("post-und-zugangsdaten", "Post und Zugangsdaten", "fa-key", "#6d28d9"),
        new(FallbackCategoryKey, "Sonstiges", "fa-folder", "#6b7280"),
        new("rente", "Rente", "fa-person-cane", "#92400e"),
        new("vorsorge", "Vorsorge", "fa-umbrella", "#0f766e"),
        new("bildung", "Bildung", "fa-graduation-cap", "#1d4ed8"),
        new("familie", "Familie", "fa-people-roof", "#be185d"),
        new("wohnen", "Wohnen", "fa-house", "#a16207"),
        new("energie-und-versorgung", "Energie und Versorgung", "fa-bolt", "#ca8a04"),
        new("telekommunikation", "Telekommunikation", "fa-tower-cell", "#0e7490"),
        new("fahrzeuge", "Fahrzeuge", "fa-car", "#334155"),
        new("reisen", "Reisen", "fa-plane", "#0369a1"),
        new("mitgliedschaften", "Mitgliedschaften", "fa-id-card", "#9333ea"),
    ];

    public static readonly IReadOnlyList<CatalogEntry> TaxCategories =
    [
        new("werbungskosten", "Werbungskosten", "fa-briefcase", "#2563eb"),
        new("arbeitsmittel", "Arbeitsmittel", "fa-laptop", "#0284c7"),
        new("fortbildungskosten", "Fortbildungskosten", "fa-graduation-cap", "#1d4ed8"),
        new("handwerkerleistungen", "Handwerkerleistungen", "fa-screwdriver-wrench", "#c2410c", "§ 35a Abs. 3 EStG – nur Arbeits-, Fahrt- und Maschinenkosten"),
        new("haushaltsnahe-dienstleistungen", "Haushaltsnahe Dienstleistungen", "fa-broom", "#ea580c", "§ 35a Abs. 2 EStG"),
        new("versicherungen", "Versicherungen", "fa-shield-halved", "#0d9488"),
        new("spenden", "Spenden", "fa-hand-holding-heart", "#db2777"),
        new("vermietung-und-verpachtung", "Vermietung und Verpachtung", "fa-house-user", "#9333ea"),
        new("nebenkosten", "Nebenkosten", "fa-house-circle-check", "#a16207"),
        new("immobilienfinanzierung", "Immobilienfinanzierung", "fa-building-columns", "#475569"),
        new("medizinische-ausgaben", "Medizinische Ausgaben", "fa-notes-medical", "#dc2626"),
        new("kinderbetreuung", "Kinderbetreuung", "fa-children", "#be185d"),
        new("sonstige", "Sonstige steuerlich relevante Ausgaben", "fa-file-invoice", "#6b7280"),
    ];

    public static string? TaxCategoryName(string? key) =>
        key is null ? null : TaxCategories.FirstOrDefault(t => t.Key == key)?.Name;

    /// <summary>Erzeugt einen stabilen, URL-tauglichen Schlüssel aus einem Anzeigenamen.</summary>
    public static string Slugify(string name)
    {
        var normalized = TextNormalizer.FoldGerman(name.Trim().ToLowerInvariant());
        var chars = new System.Text.StringBuilder(normalized.Length);
        var lastDash = false;
        foreach (var c in normalized)
        {
            if (char.IsAsciiLetterOrDigit(c)) { chars.Append(c); lastDash = false; }
            else if (!lastDash && chars.Length > 0) { chars.Append('-'); lastDash = true; }
        }
        var slug = chars.ToString().Trim('-');
        return slug.Length == 0 ? "eintrag" : slug.Length > 80 ? slug[..80].TrimEnd('-') : slug;
    }
}
