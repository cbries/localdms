using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages;

public sealed class InboxModel(IDbContextFactory<DmsDbContext> dbFactory) : PageModel
{
    public const int PageSize = 50;

    public sealed record Item(
        Guid Id, string Title, string FileName, string? Type, string? TypeIcon, string? TypeColor, string? Category, string? CategoryColor,
        string? Correspondent, DateOnly? Date, decimal? Amount, string? Currency, DateTimeOffset ImportedAt, DocumentStatus Status, AiStatus AiStatus,
        ReviewStatus Review, TaxRelevance Tax, bool HasThumbnail, int UnverifiedFields, string? Error, bool WithoutText);

    public string Filter { get; private set; } = "all";
    public IReadOnlyList<Item> Items { get; private set; } = [];
    public IReadOnlyDictionary<string, int> Counts { get; private set; } = new Dictionary<string, int>();
    public int Total { get; private set; }
    public int CurrentPage { get; private set; } = 1;
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);

    public async Task OnGetAsync(string? filter, [FromQuery] int? page, CancellationToken ct)
    {
        Filter = InboxQuery.Normalize(filter);
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var counts = new Dictionary<string, int>();
        foreach (var (key, _) in InboxQuery.Filters)
            counts[key] = await InboxQuery.Apply(db.Documents.AsNoTracking(), key).CountAsync(ct);
        Counts = counts;
        Total = counts[Filter];
        CurrentPage = Math.Clamp(page ?? 1, 1, Pages);

        var withoutTextIds = InboxQuery.WithoutText(db.Documents.AsNoTracking()).Select(d => d.Id);
        Items = await InboxQuery.Order(InboxQuery.Apply(db.Documents.AsNoTracking(), Filter))
            .Skip((CurrentPage - 1) * PageSize).Take(PageSize)
            .Select(d => new Item(
                d.Id, d.Title, d.OriginalFileName,
                d.DocumentType != null ? d.DocumentType.Name : null, d.DocumentType != null ? d.DocumentType.Icon : null, d.DocumentType != null ? d.DocumentType.Color : null,
                d.Category != null ? d.Category.Name : null, d.Category != null ? d.Category.Color : null,
                d.Correspondent != null ? d.Correspondent.Name : null, d.DocumentDate, d.AmountGross, d.Currency, d.ImportedAt,
                d.Status, d.AiStatus, d.ReviewStatus, d.TaxRelevance, d.ThumbnailPath != null,
                d.Fields.Count(f => f.EvidenceStatus == EvidenceStatus.Unverified && !f.IsConfirmed), d.ErrorMessage,
                withoutTextIds.Contains(d.Id)))
            .ToListAsync(ct);
    }

    public string ReviewUrl(Guid id) => $"/Documents/{id}?inbox={Filter}";
}
