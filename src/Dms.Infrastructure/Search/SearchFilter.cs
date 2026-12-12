using System.Text;
using Dms.Core.Domain;
using Dms.Core.Search;
using Dms.Core.Text;
using Npgsql;

namespace Dms.Infrastructure.Search;

/// <summary>Übersetzt die Filter einer <see cref="SearchRequest"/> in eine parametrisierte WHERE-Bedingung auf <c>documents d</c>.</summary>
internal sealed class SearchFilter
{
    private readonly List<NpgsqlParameter> _parameters = [];

    public string Sql { get; }

    private SearchFilter(string sql, List<NpgsqlParameter> parameters)
    {
        Sql = sql;
        _parameters = parameters;
    }

    public void ApplyTo(NpgsqlCommand command)
    {
        foreach (var p in _parameters) command.Parameters.Add(p.Clone());
    }

    public static SearchFilter Build(SearchRequest r)
    {
        var sql = new StringBuilder("d.deleted_at IS NULL");
        var parameters = new List<NpgsqlParameter>();
        void Add(string condition, string name, object value)
        {
            sql.Append(" AND ").Append(condition);
            parameters.Add(new NpgsqlParameter(name, value));
        }

        if (r.Year is { } year)
        {
            Add("d.document_date >= @f_year_from", "f_year_from", new DateOnly(Math.Clamp(year, 1, 9998), 1, 1));
            Add("d.document_date < @f_year_to", "f_year_to", new DateOnly(Math.Clamp(year, 1, 9998) + 1, 1, 1));
        }
        if (r.DateFrom is { } from) Add("d.document_date >= @f_from", "f_from", from);
        if (r.DateTo is { } to) Add("d.document_date <= @f_to", "f_to", to);
        if (r.Types.Count > 0) Add("d.document_type_id IN (SELECT id FROM document_types WHERE key = ANY(@f_types))", "f_types", r.Types.ToArray());
        if (r.Categories.Count > 0) Add("d.category_id IN (SELECT id FROM categories WHERE key = ANY(@f_categories))", "f_categories", r.Categories.ToArray());
        if (r.Tags.Count > 0)
        {
            var keys = r.Tags.Select(TextNormalizer.NameKey).Where(k => k.Length > 0).Distinct().ToArray();
            Add("(SELECT count(DISTINCT t.name_key) FROM document_tags x JOIN tags t ON t.id = x.tag_id WHERE x.document_id = d.id AND t.name_key = ANY(@f_tags)) = @f_tag_count",
                "f_tags", keys);
            parameters.Add(new NpgsqlParameter("f_tag_count", (long)keys.Length));
        }
        if (r.CorrespondentId is { } correspondentId) Add("d.correspondent_id = @f_correspondent_id", "f_correspondent_id", correspondentId);
        if (!string.IsNullOrWhiteSpace(r.Correspondent))
            Add("d.correspondent_id IN (SELECT id FROM correspondents WHERE name_key LIKE @f_correspondent)", "f_correspondent", "%" + TextNormalizer.NameKey(r.Correspondent) + "%");
        if (r.Formats.Count > 0) Add("d.format = ANY(@f_formats)", "f_formats", r.Formats.Select(f => (int)f).ToArray());
        if (r.Status is { } status) Add("d.status = @f_status", "f_status", (int)status);
        if (r.Review is { } review) Add("d.review_status = @f_review", "f_review", (int)review);
        if (r.TaxRelevant == true) sql.Append($" AND d.tax_relevance IN ({(int)TaxRelevance.Potential}, {(int)TaxRelevance.Confirmed})");
        if (r.TaxRelevant == false) sql.Append($" AND d.tax_relevance IN ({(int)TaxRelevance.None}, {(int)TaxRelevance.Rejected})");
        if (!string.IsNullOrWhiteSpace(r.TaxCategory)) Add("d.tax_category_key = @f_tax_category", "f_tax_category", r.TaxCategory);
        if (r.SourceId is { } sourceId)
            Add("EXISTS (SELECT 1 FROM document_locations l WHERE l.document_id = d.id AND l.source_id = @f_source)", "f_source", sourceId);
        if (r.DocumentIds.Count > 0) Add("d.id = ANY(@f_ids)", "f_ids", r.DocumentIds.ToArray());
        return new SearchFilter(sql.ToString(), parameters);
    }

    /// <summary>Übernimmt Filter aus der Suchsyntax (<c>jahr:</c>, <c>typ:</c>, <c>kategorie:</c>, <c>tag:</c>, <c>von:</c>, <c>format:</c>, <c>status:</c>, <c>steuer:</c>).</summary>
    public static void MergeQueryFilters(ParsedQuery parsed, SearchRequest request, IReadOnlyList<CatalogEntry> types, IReadOnlyList<CatalogEntry> categories)
    {
        foreach (var (key, raw) in parsed.Filters)
        {
            var value = raw.Trim();
            switch (key)
            {
                case "jahr":
                    var range = value.Split('-', 2);
                    if (range.Length == 2 && int.TryParse(range[0], out var y1) && int.TryParse(range[1], out var y2) && y1 is > 1900 and < 2200 && y2 is > 1900 and < 2200)
                    {
                        request.DateFrom = new DateOnly(Math.Min(y1, y2), 1, 1);
                        request.DateTo = new DateOnly(Math.Max(y1, y2), 12, 31);
                    }
                    else if (int.TryParse(value, out var year) && year is > 1900 and < 2200) request.Year = year;
                    break;
                case "typ":
                    request.Types.AddRange(MatchCatalog(types, value));
                    break;
                case "kategorie":
                    request.Categories.AddRange(MatchCatalog(categories, value));
                    break;
                case "tag":
                    request.Tags.Add(value);
                    break;
                case "von":
                    request.Correspondent = value;
                    break;
                case "format":
                    request.Formats.AddRange(ParseFormats(value));
                    if (request.Formats.Count == 0) request.Formats.Add((FileFormat)(-1));
                    break;
                case "status":
                    ApplyStatus(request, TextNormalizer.FoldGerman(value.ToLowerInvariant()));
                    break;
                case "steuer":
                    var folded = TextNormalizer.FoldGerman(value.ToLowerInvariant());
                    if (folded is "ja" or "true" or "1" or "relevant") request.TaxRelevant = true;
                    else if (folded is "nein" or "false" or "0") request.TaxRelevant = false;
                    else
                    {
                        var match = MatchCatalog(Catalog.TaxCategories, value);
                        request.TaxCategory = match.Count > 0 ? match[0] : "__none__";
                    }
                    break;
            }
        }
    }

    /// <summary>Findet Katalogeinträge über Schlüssel oder Namensanfang; ohne Treffer wird ein unmöglicher Schlüssel gesetzt (leeres Ergebnis statt ignorierter Filter).</summary>
    internal static List<string> MatchCatalog(IReadOnlyList<CatalogEntry> entries, string value)
    {
        var key = TextNormalizer.NameKey(value);
        if (key.Length == 0) return ["__none__"];
        var exact = entries.Where(e => TextNormalizer.NameKey(e.Key) == key || TextNormalizer.NameKey(e.Name) == key).Select(e => e.Key).ToList();
        if (exact.Count > 0) return exact;
        var prefix = entries.Where(e => TextNormalizer.NameKey(e.Key).StartsWith(key, StringComparison.Ordinal)
                                        || TextNormalizer.NameKey(e.Name).StartsWith(key, StringComparison.Ordinal)
                                        || TextNormalizer.NameKey(e.Name).Contains(key, StringComparison.Ordinal)).Select(e => e.Key).ToList();
        return prefix.Count > 0 ? prefix : ["__none__"];
    }

    internal static IEnumerable<FileFormat> ParseFormats(string value) => TextNormalizer.FoldGerman(value.ToLowerInvariant()) switch
    {
        "pdf" => [FileFormat.Pdf],
        "bild" or "bilder" or "image" or "jpg" or "jpeg" or "png" or "tif" or "tiff" or "foto" => [FileFormat.Image],
        "word" or "docx" or "doc" => [FileFormat.Docx, FileFormat.LegacyOffice, FileFormat.Odt, FileFormat.Rtf],
        "excel" or "xlsx" or "xls" or "tabelle" => [FileFormat.Xlsx, FileFormat.Ods, FileFormat.Csv],
        "powerpoint" or "pptx" or "praesentation" => [FileFormat.Pptx, FileFormat.Odp],
        "mail" or "email" or "e-mail" or "eml" or "msg" => [FileFormat.Eml, FileFormat.Msg],
        "text" or "txt" or "markdown" or "md" => [FileFormat.PlainText, FileFormat.Markdown],
        "html" => [FileFormat.Html],
        "office" => [FileFormat.Docx, FileFormat.Xlsx, FileFormat.Pptx, FileFormat.Odt, FileFormat.Ods, FileFormat.Odp, FileFormat.LegacyOffice, FileFormat.Rtf],
        _ => [],
    };

    private static void ApplyStatus(SearchRequest request, string value)
    {
        switch (value)
        {
            case "pruefen" or "zu-pruefen" or "review" or "ungeprueft":
                request.Review = ReviewStatus.NeedsReview;
                break;
            case "geprueft" or "reviewed":
                request.Review = ReviewStatus.Reviewed;
                break;
            case "fehler" or "failed" or "fehlgeschlagen":
                request.Status = DocumentStatus.Failed;
                break;
            case "ausstehend" or "pending" or "wartend":
                request.Status = DocumentStatus.Pending;
                break;
            case "verarbeitung" or "processing":
                request.Status = DocumentStatus.Processing;
                break;
            case "fertig" or "completed" or "abgeschlossen":
                request.Status = DocumentStatus.Completed;
                break;
            case "durchsuchbar" or "searchable":
                request.Status = DocumentStatus.Searchable;
                break;
        }
    }
}
