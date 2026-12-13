using System.Text.Json;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Search;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Documents;

public sealed class DetailsModel(IDbContextFactory<DmsDbContext> dbFactory, SearchService search, ILogger<DetailsModel> logger) : PageModel
{
    public sealed record Option(string Key, string Name);
    public sealed record FieldView(string Key, string Label, string? Value, FieldOrigin Origin, EvidenceStatus Evidence, bool Confirmed, int? Page, string? EvidenceText, string? Note);
    public sealed record LocationView(string Source, SourceKind Kind, string Path, LocationStatus Status, DateTimeOffset LastSeen, DateTimeOffset? MissingSince);
    public sealed record LinkedDocument(Guid Id, string Title, DateOnly? Date, string? Hint);
    public sealed record AnalysisView(string Model, string PromptVersion, double? Confidence, int DurationMs, bool UsedImages, int InputChars, DateTimeOffset CreatedAt, IReadOnlyList<string> Warnings, IReadOnlyList<KeyValuePair<string, string>> Suggestions);

    /// <summary>Felder, die im Metadaten-Formular eigene Eingabeelemente haben.</summary>
    public static readonly HashSet<string> CoreKeys =
    [
        FieldKeys.Title, FieldKeys.DocumentType, FieldKeys.Category, FieldKeys.Correspondent, FieldKeys.Recipient, FieldKeys.DocumentDate,
        FieldKeys.AmountGross, FieldKeys.Currency, FieldKeys.Tags, FieldKeys.Summary, FieldKeys.TaxRelevant, FieldKeys.TaxCategory, FieldKeys.TaxYear,
    ];

    public Document Doc { get; private set; } = null!;
    public IReadOnlyList<Option> Types { get; private set; } = [];
    public IReadOnlyList<Option> Categories { get; private set; } = [];
    public IReadOnlyList<FieldView> Fields { get; private set; } = [];
    public IReadOnlyList<LocationView> Locations { get; private set; } = [];
    public IReadOnlyList<DocumentVersion> History { get; private set; } = [];
    public IReadOnlyList<DocumentStep> Steps { get; private set; } = [];
    public AnalysisView? Analysis { get; private set; }
    public bool WithoutText { get; private set; }
    public int OcrReviewPageCount { get; private set; }
    public string? TaxReason { get; private set; }
    public bool InboxMode { get; private set; }
    public string InboxFilter { get; private set; } = "all";
    public Guid? PrevId { get; private set; }
    public Guid? NextId { get; private set; }
    public int InboxRemaining { get; private set; }
    public string? Query { get; private set; }
    public int? StartPage { get; private set; }
    public string ViewerKind { get; private set; } = "text";
    public IReadOnlyDictionary<string, string?> Related { get; private set; } = new Dictionary<string, string?>();
    public IReadOnlyList<LinkedDocument> SameSender { get; private set; } = [];
    public IReadOnlyList<LinkedDocument> Similar { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id, string? q, [FromQuery] int? page, string? inbox, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.Documents.AsNoTracking().AsSplitQuery()
            .Include(d => d.DocumentType).Include(d => d.Category).Include(d => d.Correspondent)
            .Include(d => d.Tags).ThenInclude(t => t.Tag)
            .FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null) return NotFound();
        Doc = doc;
        Query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        StartPage = page is > 0 ? page : null;
        InboxMode = !string.IsNullOrEmpty(inbox) && inbox != "0";
        InboxFilter = InboxQuery.Normalize(inbox);

        Types = await db.DocumentTypes.AsNoTracking().Where(t => t.IsActive || t.Id == doc.DocumentTypeId).OrderBy(t => t.SortOrder).Select(t => new Option(t.Key, t.Name)).ToListAsync(ct);
        Categories = await db.Categories.AsNoTracking().Where(c => c.IsActive || c.Id == doc.CategoryId).OrderBy(c => c.SortOrder).Select(c => new Option(c.Key, c.Name)).ToListAsync(ct);

        var fields = await db.Fields.AsNoTracking().Where(f => f.DocumentId == id).ToListAsync(ct);
        TaxReason = fields.FirstOrDefault(f => f.Key == FieldKeys.TaxReason)?.Value;
        Fields = fields
            .OrderBy(f => FieldOrder(f.Key)).ThenBy(f => f.Key)
            .Select(f => new FieldView(f.Key, FieldKeys.Label(f.Key), f.Value, f.Origin, f.EvidenceStatus, f.IsConfirmed, f.PageNumber, f.Evidence, f.Note))
            .ToList();

        Locations = await db.Locations.AsNoTracking().Where(l => l.DocumentId == id).OrderBy(l => l.Status).ThenBy(l => l.RelativePath)
            .Select(l => new LocationView(l.Source!.Name, l.Source.Kind, l.Source.Kind == SourceKind.Managed ? l.RelativePath : l.Source.RootPath + "/" + l.RelativePath,
                l.Status, l.LastSeenAt, l.MissingSince))
            .ToListAsync(ct);
        History = await db.Versions.AsNoTracking().Where(v => v.DocumentId == id).OrderByDescending(v => v.CreatedAt).Take(50).ToListAsync(ct);
        Steps = await db.Steps.AsNoTracking().Where(s => s.DocumentId == id).OrderBy(s => s.Step).ToListAsync(ct);
        if (doc.Format is FileFormat.Pdf or FileFormat.Image)
            OcrReviewPageCount = await db.Pages.AsNoTracking().CountAsync(p => p.DocumentId == id && p.Source == PageTextSource.Ocr
                && (p.OcrConfidence == null || p.OcrConfidence < OcrQualityRules.LowConfidenceThreshold), ct);
        WithoutText = await InboxQuery.WithoutText(db.Documents.AsNoTracking().Where(d => d.Id == id)).AnyAsync(ct);

        var analysis = await db.AiAnalyses.AsNoTracking().Where(a => a.DocumentId == id).OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        if (analysis is not null)
        {
            List<string> warnings;
            try { warnings = JsonSerializer.Deserialize<List<string>>(analysis.Warnings) ?? []; }
            catch (JsonException) { warnings = []; }
            using var raw = JsonDocument.Parse(analysis.RawResponse);
            var suggestions = new List<KeyValuePair<string, string>>();
            if (raw.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var (key, label) in FieldKeys.Labels)
                {
                    if (!raw.RootElement.TryGetProperty(key, out var value)) continue;
                    var text = value.ValueKind switch
                    {
                        JsonValueKind.String => value.GetString(),
                        JsonValueKind.Number => value.GetRawText(),
                        JsonValueKind.True => "Ja",
                        JsonValueKind.False => "Nein",
                        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString())),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(text)) suggestions.Add(new(label, text));
                }
            }
            Analysis = new AnalysisView(analysis.Model, analysis.PromptVersion, analysis.Confidence, analysis.DurationMs, analysis.UsedImages, analysis.InputChars, analysis.CreatedAt, warnings, suggestions);
        }

        var related = History.Where(v => v.RelatedDocumentId is not null).Select(v => v.RelatedDocumentId!.Value).Distinct().ToList();
        if (related.Count > 0)
            Related = await db.Documents.AsNoTracking().Where(d => related.Contains(d.Id)).ToDictionaryAsync(d => d.Id.ToString(), d => (string?)d.Title, ct);

        if (doc.CorrespondentId is { } senderId)
        {
            SameSender = await db.Documents.AsNoTracking()
                .Where(x => x.CorrespondentId == senderId && x.Id != id && x.DeletedAt == null)
                .OrderBy(x => x.DocumentDate == null).ThenByDescending(x => x.DocumentDate).ThenByDescending(x => x.ImportedAt).Take(6)
                .Select(x => new LinkedDocument(x.Id, x.Title, x.DocumentDate, x.DocumentType != null ? x.DocumentType.Name : null))
                .ToListAsync(ct);
        }
        var similar = await search.SimilarDocumentsAsync(id, 6, ct);
        if (similar.Count > 0)
        {
            var ids = similar.Select(s => s.Id).ToList();
            var titles = await db.Documents.AsNoTracking().Where(x => ids.Contains(x.Id) && x.DeletedAt == null)
                .Select(x => new { x.Id, x.Title, x.DocumentDate }).ToDictionaryAsync(x => x.Id, ct);
            Similar = similar.Where(s => titles.ContainsKey(s.Id))
                .Select(s => new LinkedDocument(s.Id, titles[s.Id].Title, titles[s.Id].DocumentDate, $"{s.Similarity:P0} ähnlich"))
                .ToList();
        }

        ViewerKind = doc.OcrPdfPath is not null || doc.PreviewPdfPath is not null || doc.Format == FileFormat.Pdf ? "pdf"
            : doc.Format == FileFormat.Image ? "image" : "text";

        await LoadInboxNavigationAsync(db, doc, ct);
        await RecordViewAsync(db, id, ct);
        return Page();
    }

    private async Task LoadInboxNavigationAsync(DmsDbContext db, Document doc, CancellationToken ct)
    {
        var inbox = InboxQuery.Apply(db.Documents.AsNoTracking(), InboxFilter);
        InboxRemaining = await inbox.CountAsync(d => d.Id != doc.Id, ct);
        if (!InboxMode) return;
        // Reihenfolge exakt wie in der Posteingangsliste (Sortierung durch die Datenbank).
        var ordered = await InboxQuery.Order(inbox).Select(d => d.Id).Take(20000).ToListAsync(ct);
        var index = ordered.IndexOf(doc.Id);
        if (index < 0)
        {
            NextId = ordered.Count > 0 ? ordered[0] : null;
            return;
        }
        if (index > 0) PrevId = ordered[index - 1];
        if (index + 1 < ordered.Count) NextId = ordered[index + 1];
        else if (ordered.Count > 1) NextId = ordered[0];
    }

    private async Task RecordViewAsync(DmsDbContext db, Guid id, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var updated = await db.RecentViews.Where(v => v.UserId == userId && v.DocumentId == id).ExecuteUpdateAsync(s => s.SetProperty(v => v.ViewedAt, now), ct);
            if (updated == 0)
            {
                db.RecentViews.Add(new RecentView { UserId = userId, DocumentId = id, ViewedAt = now });
                await db.SaveChangesAsync(ct);
            }
            // Verlauf je Benutzer auf 50 Einträge begrenzen.
            var cutoff = await db.RecentViews.Where(v => v.UserId == userId).OrderByDescending(v => v.ViewedAt).Skip(50).Select(v => (DateTimeOffset?)v.ViewedAt).FirstOrDefaultAsync(ct);
            if (cutoff is not null) await db.RecentViews.Where(v => v.UserId == userId && v.ViewedAt <= cutoff).ExecuteDeleteAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogDebug(ex, "Zuletzt-angesehen-Eintrag konnte nicht gespeichert werden.");
        }
    }

    private static int FieldOrder(string key) => key switch
    {
        FieldKeys.InvoiceNumber or FieldKeys.CustomerNumber or FieldKeys.ContractNumber => 0,
        FieldKeys.InvoiceDate or FieldKeys.ServiceDate or FieldKeys.ServicePeriod or FieldKeys.DueDate or FieldKeys.PaymentDate or FieldKeys.ContractEnd => 1,
        FieldKeys.AmountNet or FieldKeys.AmountTax or FieldKeys.AmountPaid or FieldKeys.LaborCosts or FieldKeys.MaterialCosts => 2,
        FieldKeys.Iban => 3,
        _ => CoreKeys.Contains(key) ? 9 : 5,
    };

    public string? FieldValue(string key) => Fields.FirstOrDefault(f => f.Key == key)?.Value;

    public FieldView? Field(string key) => Fields.FirstOrDefault(f => f.Key == key);

    public bool IsLocked(string key) => Doc.LockedFields.Contains(key, StringComparer.OrdinalIgnoreCase);

    public string TagsValue => string.Join(", ", Doc.Tags.Where(t => t.Tag is not null).Select(t => t.Tag!.Name).Order(StringComparer.CurrentCultureIgnoreCase));

    public string TaxRelevanceValue => Doc.TaxRelevance switch
    {
        TaxRelevance.Potential => "potential",
        TaxRelevance.Confirmed => "confirmed",
        TaxRelevance.Rejected => "rejected",
        _ => "none",
    };

    public static string VersionLabel(string kind) => kind switch
    {
        "imported" => "Importiert",
        "new-version" => "Neue Version erkannt",
        "moved" => "Verschoben",
        "renamed" => "Umbenannt",
        "duplicate-found" => "Duplikat gefunden",
        "replaced-by" => "Ersetzt durch neuere Version",
        "restored" => "Wiederhergestellt",
        _ => kind,
    };
}
