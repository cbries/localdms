using Dms.Core.Domain;
using Dms.Infrastructure.Data;

namespace Dms.Web.Infrastructure;

/// <summary>Gemeinsame Definition des Posteingangs (Liste und Prüfmodus müssen dieselbe Auswahl und Reihenfolge verwenden).</summary>
public static class InboxQuery
{
    public static readonly IReadOnlyList<(string Key, string Label)> Filters =
    [
        ("all", "Alle offenen"),
        ("needs", "Prüfung nötig"),
        ("new", "Ungeprüft"),
        ("no-text", "Ohne erkannten Text"),
        ("processing", "In Verarbeitung"),
        ("failed", "Fehlgeschlagen"),
    ];

    public static string Normalize(string? filter) => Filters.Any(f => f.Key == filter) ? filter! : "all";

    public static IQueryable<Document> Apply(IQueryable<Document> documents, string? filter)
    {
        var query = documents.Where(d => d.DeletedAt == null && d.ReviewStatus != ReviewStatus.Reviewed);
        return Normalize(filter) switch
        {
            "needs" => query.Where(d => d.ReviewStatus == ReviewStatus.NeedsReview),
            "new" => query.Where(d => d.ReviewStatus == ReviewStatus.New),
            "no-text" => WithoutText(query),
            "processing" => query.Where(d => d.Status == DocumentStatus.Pending || d.Status == DocumentStatus.Processing),
            "failed" => query.Where(d => d.Status == DocumentStatus.Failed),
            _ => query,
        };
    }

    public static IQueryable<Document> WithoutText(IQueryable<Document> documents) =>
        documents.Where(d => (d.Status == DocumentStatus.Searchable || d.Status == DocumentStatus.Completed)
            && d.Steps.Any(s => s.Step == PipelineStep.Index && s.Status == StepStatus.Succeeded)
            && !d.Pages.Any(p => p.CharCount > 0));

    /// <summary>Neueste zuerst; bei gleichem Importzeitpunkt entscheidet die ID (stabil in Datenbank und Speicher).</summary>
    public static IOrderedQueryable<Document> Order(IQueryable<Document> documents) =>
        documents.OrderByDescending(d => d.ImportedAt).ThenByDescending(d => d.Id);
}
