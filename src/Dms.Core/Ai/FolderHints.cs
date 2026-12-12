using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.Core.Ai;

/// <summary>Leitet aus der bisherigen Ordnerstruktur unverbindliche Hinweise ab (aus dem Referenzprojekt übernommen).</summary>
public static class FolderHints
{
    /// <summary>Ordnerpfad ohne Dateiname, z. B. "Versicherungen/2023".</summary>
    public static string? FolderOf(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash <= 0 ? null : normalized[..slash];
    }

    /// <summary>Findet die Kategorie, deren Name einem Ordnernamen entspricht (tiefster Treffer gewinnt).</summary>
    public static string? MatchCategory(string? relativePath, IEnumerable<CatalogEntry> categories)
    {
        var folder = FolderOf(relativePath);
        if (folder is null) return null;
        var list = categories.ToList();
        string? match = null;
        foreach (var segment in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = TextNormalizer.NameKey(segment);
            if (key.Length < 3) continue;
            var category = list.FirstOrDefault(c => TextNormalizer.NameKey(c.Name) == key || TextNormalizer.NameKey(c.Key) == key);
            if (category is not null && category.Key != Catalog.FallbackCategoryKey) match = category.Key;
        }
        return match;
    }
}

public sealed record CorrectionRuleData(Guid Id, string CorrespondentKey, string? DocumentTypeKey, string? SetCategoryKey, string? SetDocumentTypeKey, IReadOnlyList<string> AddTags, string? SetTaxCategoryKey, DateTimeOffset CreatedAt);

/// <summary>Wendet gelernte Korrekturregeln an (Absender [+ Typ] → Kategorie/Typ/Tags/Steuerkategorie).</summary>
public static class CorrectionRuleMatcher
{
    public static CorrectionRuleData? FindBest(IEnumerable<CorrectionRuleData> rules, string? correspondent, string? documentTypeKey)
    {
        if (string.IsNullOrWhiteSpace(correspondent)) return null;
        var key = TextNormalizer.NameKey(correspondent);
        if (key.Length == 0) return null;
        return rules
            .Where(r => r.CorrespondentKey == key && (r.DocumentTypeKey is null || r.DocumentTypeKey == documentTypeKey))
            .OrderByDescending(r => r.DocumentTypeKey is not null)
            .ThenByDescending(r => r.CreatedAt)
            .FirstOrDefault();
    }
}
