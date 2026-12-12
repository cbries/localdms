using Dms.Core.Domain;

namespace Dms.Infrastructure.Search;

public enum SearchMode { Auto = 0, Exact = 1, Semantic = 2 }

public enum SearchSort { Relevance = 0, DateDesc = 1, DateAsc = 2, ImportedDesc = 3, TitleAsc = 4 }

/// <summary>Suchanfrage aus Suchfeld (inkl. Filter-Syntax wie <c>jahr:2024</c>) und UI-Filtern.</summary>
public sealed class SearchRequest
{
    public string? Query { get; set; }
    public SearchMode Mode { get; set; }
    public SearchSort? Sort { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
    public int? Year { get; set; }
    public DateOnly? DateFrom { get; set; }
    public DateOnly? DateTo { get; set; }
    public List<string> Types { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public Guid? CorrespondentId { get; set; }
    public string? Correspondent { get; set; }
    public List<FileFormat> Formats { get; set; } = [];
    public DocumentStatus? Status { get; set; }
    public ReviewStatus? Review { get; set; }
    public bool? TaxRelevant { get; set; }
    public string? TaxCategory { get; set; }
    public Guid? SourceId { get; set; }
    /// <summary>Einschränkung auf bestimmte Dokumente (z. B. für den Assistenten).</summary>
    public List<Guid> DocumentIds { get; set; } = [];

    public bool HasFilters => Year is not null || DateFrom is not null || DateTo is not null || Types.Count > 0 || Categories.Count > 0 || Tags.Count > 0
        || CorrespondentId is not null || !string.IsNullOrWhiteSpace(Correspondent) || Formats.Count > 0 || Status is not null || Review is not null
        || TaxRelevant is not null || TaxCategory is not null || SourceId is not null || DocumentIds.Count > 0;
}

public sealed record SearchTag(string Name, string Color);

public sealed record SearchSnippet(int? Page, string Html);

public sealed record SearchHit(
    Guid Id,
    string Title,
    string FileName,
    string? TypeName,
    string? TypeIcon,
    string? TypeColor,
    string? CategoryName,
    string? CategoryColor,
    DateOnly? DocumentDate,
    string? Correspondent,
    IReadOnlyList<SearchTag> Tags,
    bool HasThumbnail,
    int? BestPage,
    int MatchingPages,
    IReadOnlyList<SearchSnippet> Snippets,
    IReadOnlyList<string> MatchKinds,
    double Score,
    DocumentStatus Status,
    AiStatus AiStatus,
    ReviewStatus ReviewStatus,
    TaxRelevance TaxRelevance,
    decimal? AmountGross,
    string? Currency,
    int PageCount,
    FileFormat Format,
    DateTimeOffset ImportedAt);

public sealed record FacetValue(string Key, string Label, int Count);

public sealed record SearchFacets(IReadOnlyList<FacetValue> Types, IReadOnlyList<FacetValue> Categories, IReadOnlyList<FacetValue> Years, IReadOnlyList<FacetValue> Tags)
{
    public static readonly SearchFacets Empty = new([], [], [], []);
}

public sealed record SearchResponse(
    string Query,
    IReadOnlyList<SearchHit> Hits,
    int Total,
    int Page,
    int PageSize,
    string? DidYouMean,
    bool SemanticUsed,
    string? SemanticNotice,
    SearchFacets Facets,
    IReadOnlyList<string> HighlightTerms,
    long ElapsedMs)
{
    public int PageCount => PageSize <= 0 ? 1 : Math.Max(1, (Total + PageSize - 1) / PageSize);
}
