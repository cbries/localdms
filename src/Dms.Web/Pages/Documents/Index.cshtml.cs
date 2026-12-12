using System.Globalization;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Search;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Documents;

public sealed class IndexModel(SearchService search, IDbContextFactory<DmsDbContext> dbFactory, ILogger<IndexModel> logger) : PageModel
{
    public sealed record TrashItem(Guid Id, string Title, string FileName, string? Type, string? TypeIcon, string? TypeColor, DateOnly? Date, DateTimeOffset DeletedAt, long Size);
    public sealed record Option(string Key, string Name);

    public SearchRequest Search { get; } = new();
    public SearchResponse? Result { get; private set; }
    public string? Error { get; private set; }
    public bool Trash { get; private set; }
    public IReadOnlyList<TrashItem> TrashItems { get; private set; } = [];
    public int TrashTotal { get; private set; }
    public int TrashPage { get; private set; } = 1;
    public const int TrashPageSize = 50;
    public IReadOnlyList<Option> Sources { get; private set; } = [];
    public IReadOnlyList<Option> TypeOptions { get; private set; } = [];
    public IReadOnlyList<Option> CategoryOptions { get; private set; } = [];
    public IReadOnlyList<SavedSearch> SavedSearches { get; private set; } = [];

    public string Query => Search.Query ?? string.Empty;
    public string SortValue => Search.Sort?.ToString() ?? string.Empty;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var q = HttpContext.Request.Query;
        Trash = q["trash"] == "1";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).Select(s => new Option(s.Id.ToString(), s.Name)).ToListAsync(ct);
        TypeOptions = await db.DocumentTypes.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.SortOrder).Select(t => new Option(t.Key, t.Name)).ToListAsync(ct);
        CategoryOptions = await db.Categories.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.SortOrder).Select(c => new Option(c.Key, c.Name)).ToListAsync(ct);
        var userId = User.GetUserId();
        SavedSearches = await db.SavedSearches.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.Name).Take(100).ToListAsync(ct);

        if (Trash)
        {
            TrashPage = int.TryParse(q["page"], out var tp) ? Math.Max(1, tp) : 1;
            var trash = db.Documents.AsNoTracking().Where(d => d.DeletedAt != null);
            TrashTotal = await trash.CountAsync(ct);
            TrashItems = await trash.OrderByDescending(d => d.DeletedAt).Skip((TrashPage - 1) * TrashPageSize).Take(TrashPageSize)
                .Select(d => new TrashItem(d.Id, d.Title, d.OriginalFileName, d.DocumentType!.Name, d.DocumentType.Icon, d.DocumentType.Color, d.DocumentDate, d.DeletedAt!.Value, d.SizeBytes))
                .ToListAsync(ct);
            return;
        }

        Search.Query = q["q"].ToString().Trim();
        if (Search.Query.Length > 500) Search.Query = Search.Query[..500];
        Search.Mode = Enum.TryParse<SearchMode>(q["mode"], true, out var mode) ? mode : SearchMode.Auto;
        Search.Sort = Enum.TryParse<SearchSort>(q["sort"], true, out var sort) ? sort : null;
        Search.Page = int.TryParse(q["page"], out var page) ? page : 1;
        Search.PageSize = int.TryParse(q["size"], out var size) ? size : 0;
        Search.Year = int.TryParse(q["year"], out var year) ? year : null;
        Search.DateFrom = DateOnly.TryParse(q["from"], CultureInfo.InvariantCulture, out var from) ? from : null;
        Search.DateTo = DateOnly.TryParse(q["to"], CultureInfo.InvariantCulture, out var to) ? to : null;
        Search.Types = q["type"].Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList();
        Search.Categories = q["category"].Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList();
        Search.Tags = q["tag"].Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList();
        Search.CorrespondentId = Guid.TryParse(q["correspondentId"], out var cid) ? cid : null;
        Search.Correspondent = string.IsNullOrWhiteSpace(q["correspondent"]) ? null : q["correspondent"].ToString().Trim();
        Search.Formats = q["format"].Select(v => Enum.TryParse<FileFormat>(v, true, out var f) ? f : FileFormat.Unknown).Where(f => f != FileFormat.Unknown).ToList();
        Search.Status = Enum.TryParse<DocumentStatus>(q["status"], true, out var status) ? status : null;
        Search.Review = Enum.TryParse<ReviewStatus>(q["review"], true, out var review) ? review : null;
        Search.TaxRelevant = q["tax"] == "1" ? true : q["tax"] == "0" ? false : null;
        Search.TaxCategory = string.IsNullOrWhiteSpace(q["taxcat"]) ? null : q["taxcat"].ToString();
        Search.SourceId = Guid.TryParse(q["source"], out var sid) ? sid : null;

        try
        {
            Result = await search.SearchAsync(Search, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Suche fehlgeschlagen: {Query}", Search.Query);
            Error = "Die Suche konnte nicht ausgeführt werden. Bitte die Eingabe vereinfachen oder später erneut versuchen.";
        }
    }

    public string DetailsUrl(SearchHit hit)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Search.Query)) parts.Add("q=" + Uri.EscapeDataString(Search.Query));
        if (hit.BestPage is { } p) parts.Add("page=" + p);
        return "/Documents/" + hit.Id + (parts.Count > 0 ? "?" + string.Join('&', parts) : string.Empty);
    }

    public bool HasActiveFilters => Search.HasFilters || Search.Mode != SearchMode.Auto;

    public IEnumerable<(string Label, string RemoveUrl)> ActiveFilters()
    {
        var r = HttpContext.Request;
        if (Search.Year is not null) yield return ($"Jahr {Search.Year}", Markup.With(r, ("year", null), ("page", null)));
        if (Search.DateFrom is not null) yield return ($"ab {Ui.Date(Search.DateFrom)}", Markup.With(r, ("from", null), ("page", null)));
        if (Search.DateTo is not null) yield return ($"bis {Ui.Date(Search.DateTo)}", Markup.With(r, ("to", null), ("page", null)));
        foreach (var t in r.Query["type"]) yield return ($"Typ: {TypeOptions.FirstOrDefault(o => o.Key == t)?.Name ?? t}", Markup.Toggle(r, "type", t!));
        foreach (var c in r.Query["category"]) yield return ($"Kategorie: {CategoryOptions.FirstOrDefault(o => o.Key == c)?.Name ?? c}", Markup.Toggle(r, "category", c!));
        foreach (var t in r.Query["tag"]) yield return ($"Tag: {t}", Markup.Toggle(r, "tag", t!));
        if (Search.Correspondent is not null) yield return ($"Absender: {Search.Correspondent}", Markup.With(r, ("correspondent", null), ("page", null)));
        if (Search.CorrespondentId is not null) yield return ("Absender (ausgewählt)", Markup.With(r, ("correspondentId", null), ("page", null)));
        foreach (var f in r.Query["format"]) yield return ($"Format: {f}", Markup.Toggle(r, "format", f!));
        if (Search.Status is { } s) yield return ($"Status: {Ui.Status(s).Label}", Markup.With(r, ("status", null), ("page", null)));
        if (Search.Review is { } rv) yield return ($"Prüfung: {Ui.Review(rv).Label}", Markup.With(r, ("review", null), ("page", null)));
        if (Search.TaxRelevant is { } tax) yield return (tax ? "Steuerrelevant" : "Nicht steuerrelevant", Markup.With(r, ("tax", null), ("page", null)));
        if (Search.TaxCategory is { } tc) yield return ($"Steuerkategorie: {Dms.Core.Domain.Catalog.TaxCategoryName(tc)}", Markup.With(r, ("taxcat", null), ("page", null)));
        if (Search.SourceId is { } sid) yield return ($"Quelle: {Sources.FirstOrDefault(o => o.Key == sid.ToString())?.Name ?? "?"}", Markup.With(r, ("source", null), ("page", null)));
        if (Search.Mode == SearchMode.Exact) yield return ("Nur exakte Treffer", Markup.With(r, ("mode", null), ("page", null)));
        if (Search.Mode == SearchMode.Semantic) yield return ("Nur Bedeutungssuche", Markup.With(r, ("mode", null), ("page", null)));
    }
}
