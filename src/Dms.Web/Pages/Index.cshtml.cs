using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages;

public sealed class IndexModel(IDbContextFactory<DmsDbContext> dbFactory, MonitorService monitor, SettingsService settingsService) : PageModel
{
    public sealed record DocItem(Guid Id, string Title, string FileName, DateOnly? Date, string? Type, string? TypeIcon, string? TypeColor,
        string? Correspondent, bool HasThumbnail, DocumentStatus Status, ReviewStatus Review, DateTimeOffset At);

    public sealed record CountItem(string Key, string Name, string Color, string Icon, int Count);

    public DocumentStats Stats { get; private set; } = null!;
    public MonitorSummary Summary { get; private set; } = null!;
    public AiInfo Ai { get; private set; } = null!;
    public int Inbox { get; private set; }
    public int TaxOpen { get; private set; }
    public int SourceCount { get; private set; }
    public IReadOnlyList<DocItem> Recent { get; private set; } = [];
    public IReadOnlyList<DocItem> Viewed { get; private set; } = [];
    public IReadOnlyList<SavedSearch> Searches { get; private set; } = [];
    public IReadOnlyList<CountItem> Categories { get; private set; } = [];
    public IReadOnlyList<CountItem> Types { get; private set; } = [];
    public int CurrentYear { get; } = DateTime.Today.Year;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var userId = User.GetUserId();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        Stats = await monitor.GetDocumentStatsAsync(db, ct);
        Summary = await monitor.GetSummaryAsync(ct);
        Ai = await monitor.GetAiInfoAsync(await settingsService.GetAsync(ct), ct);
        Inbox = Summary.Inbox;
        TaxOpen = await db.Documents.CountAsync(d => d.DeletedAt == null && d.TaxRelevance == TaxRelevance.Potential, ct);
        SourceCount = await db.Sources.CountAsync(s => s.Kind == SourceKind.Reference, ct);

        var live = db.Documents.AsNoTracking().Where(d => d.DeletedAt == null);
        Recent = await live.OrderByDescending(d => d.ImportedAt).Take(8)
            .Select(d => new DocItem(d.Id, d.Title, d.OriginalFileName, d.DocumentDate, d.DocumentType!.Name, d.DocumentType.Icon, d.DocumentType.Color,
                d.Correspondent!.Name, d.ThumbnailPath != null, d.Status, d.ReviewStatus, d.ImportedAt))
            .ToListAsync(ct);

        if (userId is not null)
        {
            Viewed = await db.RecentViews.AsNoTracking().Where(v => v.UserId == userId && v.Document!.DeletedAt == null)
                .OrderByDescending(v => v.ViewedAt).Take(6)
                .Select(v => new DocItem(v.DocumentId, v.Document!.Title, v.Document.OriginalFileName, v.Document.DocumentDate, v.Document.DocumentType!.Name,
                    v.Document.DocumentType.Icon, v.Document.DocumentType.Color, v.Document.Correspondent!.Name, v.Document.ThumbnailPath != null,
                    v.Document.Status, v.Document.ReviewStatus, v.ViewedAt))
                .ToListAsync(ct);
            Searches = await db.SavedSearches.AsNoTracking().Where(s => s.UserId == userId && s.ShowOnDashboard).OrderBy(s => s.Name).Take(12).ToListAsync(ct);
        }

        Categories = await live.Where(d => d.CategoryId != null)
            .GroupBy(d => new { d.Category!.Key, d.Category.Name, d.Category.Color, d.Category.Icon })
            .OrderByDescending(g => g.Count()).Take(8)
            .Select(g => new CountItem(g.Key.Key, g.Key.Name, g.Key.Color, g.Key.Icon, g.Count()))
            .ToListAsync(ct);
        Types = await live.Where(d => d.DocumentTypeId != null)
            .GroupBy(d => new { d.DocumentType!.Key, d.DocumentType.Name, d.DocumentType.Color, d.DocumentType.Icon })
            .OrderByDescending(g => g.Count()).Take(8)
            .Select(g => new CountItem(g.Key.Key, g.Key.Name, g.Key.Color, g.Key.Icon, g.Count()))
            .ToListAsync(ct);
    }

    public static string SearchUrl(SavedSearch search) => "/Documents?" + (string.IsNullOrEmpty(search.Filters) ? "q=" + Uri.EscapeDataString(search.Query) : search.Filters);
}
