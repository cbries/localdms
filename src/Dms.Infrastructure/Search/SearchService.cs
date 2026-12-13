using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dms.Core.Domain;
using Dms.Core.Search;
using Dms.Core.Text;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Search;

/// <summary>
/// Hybride Suche: Volltext auf Seiten- und Dokumentebene (PostgreSQL FTS, deutsche Konfiguration), normalisierte
/// Kennungen (IBAN, Rechnungs-/Vertragsnummern, Beträge, Daten), Tippfehlertoleranz über das Suchlexikon (pg_trgm)
/// und – sofern verfügbar – semantische Suche (pgvector). Die Listen werden per Reciprocal Rank Fusion kombiniert.
/// Ohne Ollama funktioniert die klassische Suche unverändert.
/// </summary>
public sealed partial class SearchService(NpgsqlDataSource dataSource, SettingsService settingsService, EmbeddingService embeddings, ILogger<SearchService> logger)
{
    public const int RrfK = 60;
    private const int CandidateLimit = 200;
    /// <summary>Semantische Treffer müssen höchstens so weit unter dem besten liegen; ein sehr guter Treffer zieht so kein Rauschen mit.</summary>
    private const double SemanticRelativeBand = 0.15;
    private const string MarkStart = "\u27E6";
    private const string MarkEnd = "\u27E7";
    private const string HeadlineOptions = "StartSel=\u27E6, StopSel=\u27E7, MaxWords=32, MinWords=12, ShortWord=2, MaxFragments=2, FragmentDelimiter=\" … \"";

    private sealed class Candidate(Guid id)
    {
        public Guid Id { get; } = id;
        public double Score { get; set; }
        public HashSet<string> Kinds { get; } = [];
        public int MatchingPages { get; set; }
        public int? IdentifierPage { get; set; }
        public string? IdentifierValue { get; set; }
        public int? SemanticPage { get; set; }
        public string? SemanticText { get; set; }
        public double Similarity { get; set; }
    }

    private sealed record Ranked(Guid Id, double Score);

    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var settings = await settingsService.GetAsync(ct);
        request.PageSize = Math.Clamp(request.PageSize <= 0 ? settings.Search.PageSize : request.PageSize, 1, 100);
        request.Page = Math.Clamp(request.Page, 1, 10_000);
        var parsed = SearchQueryParser.Parse(request.Query);

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var (types, categories) = await LoadCatalogsAsync(connection, ct);
        SearchFilter.MergeQueryFilters(parsed, request, types, categories);
        var filter = SearchFilter.Build(request);

        if (parsed.IsEmpty) return await BrowseAsync(connection, request, filter, watch, ct);

        var semanticWanted = request.Mode != SearchMode.Exact && settings.Ai.Enabled && settings.Search.SemanticEnabled
                             && parsed.FreeText.Length >= 3 && parsed.PositiveWords.Any(w => w.Any(char.IsLetter));
        var semanticTask = semanticWanted ? EmbedQueryWithTimeoutAsync(parsed.FreeText, settings.Search.SemanticTimeoutSeconds, ct) : null;

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var candidates = new Dictionary<Guid, Candidate>();
        var exactQuery = TsQueryBuilder.Build(parsed);
        var highlightQuery = exactQuery;
        var highlightTerms = parsed.PositiveWords.ToList();
        string? didYouMean = null;
        var exactHits = 0;

        // „Nach Bedeutung“ ohne verfügbare Bedeutungssuche: klassisch suchen statt eine leere Liste zu zeigen.
        var classic = request.Mode != SearchMode.Semantic || semanticTask is null || (await semanticTask).Embedding is null;

        if (classic && exactQuery is not null)
        {
            var pages = await PageMatchesAsync(connection, exactQuery, filter, ct);
            Fuse(candidates, pages.Select(p => new Ranked(p.Id, p.Score)), 1.0, "Volltext");
            foreach (var (id, _, count) in pages) candidates[id].MatchingPages = count;
            var docs = await DocumentMatchesAsync(connection, exactQuery, filter, ct);
            Fuse(candidates, docs, 1.0, "Titel/Metadaten");
            exactHits = candidates.Count;
        }

        if (classic)
        {
            var identifiers = await IdentifierMatchesAsync(connection, parsed, filter, ct);
            Fuse(candidates, identifiers.Select(i => new Ranked(i.Id, i.Score)), 1.5, "Kennung");
            foreach (var hit in identifiers)
            {
                candidates[hit.Id].IdentifierPage = hit.Page;
                candidates[hit.Id].IdentifierValue = hit.Value;
            }
        }

        if (classic && request.Mode != SearchMode.Exact && settings.Search.FuzzyEnabled)
        {
            await ConfigureFuzzyAsync(connection, settings.Search.FuzzyThreshold, ct);
            var expansions = await ExpandAsync(connection, parsed, ct);
            var fuzzyQuery = TsQueryBuilder.Build(parsed, w => expansions.TryGetValue(w.ToLowerInvariant(), out var e) ? e.Terms : [], prefixAll: true);
            if (fuzzyQuery is not null)
            {
                var fuzzy = await FuzzyMatchesAsync(connection, fuzzyQuery, parsed.FreeText.ToLowerInvariant(), filter, ct);
                Fuse(candidates, fuzzy, 0.5, "Ähnliche Schreibweise");
                highlightQuery = fuzzyQuery;
                highlightTerms.AddRange(expansions.Values.SelectMany(e => e.Terms).Take(12));
            }
            if (exactHits < 3) didYouMean = BuildSuggestion(parsed, expansions);
        }

        var semanticUsed = false;
        string? semanticNotice = null;
        if (semanticTask is not null)
        {
            var (embedding, notice) = await semanticTask;
            semanticNotice = notice;
            if (embedding is { } q)
            {
                var semantic = await SemanticMatchesAsync(connection, transaction, q.Model, q.Vector, filter, Chunking.From(settings.Search).Key,
                    settings.Search.SemanticMinSimilarity, ct);
                Fuse(candidates, semantic.Select(s => new Ranked(s.Id, s.Similarity)), 0.8, "Bedeutung");
                foreach (var hit in semantic)
                {
                    var c = candidates[hit.Id];
                    c.SemanticPage = hit.Page;
                    c.SemanticText = hit.Text;
                    c.Similarity = hit.Similarity;
                }
                semanticUsed = true;
            }
        }
        else if (request.Mode == SearchMode.Semantic)
        {
            semanticNotice = "Semantische Suche ist deaktiviert oder die Anfrage ist zu kurz – es wird klassisch gesucht.";
        }

        if (candidates.Count > 0 && parsed.ExcludedTerms.Any())
            foreach (var id in await ExcludedAsync(connection, candidates.Keys.ToArray(), parsed, ct)) candidates.Remove(id);

        var ordered = await OrderAsync(connection, candidates.Values.ToList(), request.Sort ?? SearchSort.Relevance, ct);
        var total = ordered.Count;
        var pageItems = ordered.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToList();
        var hits = await LoadHitsAsync(connection, pageItems, highlightQuery, ct);
        var facets = total == 0 ? SearchFacets.Empty : await FacetsAsync(connection, "d.id = ANY(@scope_ids)", cmd => cmd.Parameters.AddWithValue("scope_ids", ordered.Select(c => c.Id).ToArray()), ct);
        await transaction.CommitAsync(ct);

        logger.LogDebug("Suche \"{Query}\": {Total} Treffer in {Ms} ms (semantisch: {Semantic}).", request.Query, total, watch.ElapsedMilliseconds, semanticUsed);
        return new SearchResponse(request.Query ?? string.Empty, hits, total, request.Page, request.PageSize, didYouMean, semanticUsed, semanticNotice, facets,
            highlightTerms.Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList(), watch.ElapsedMilliseconds);
    }

    private static void Fuse(Dictionary<Guid, Candidate> candidates, IEnumerable<Ranked> list, double weight, string kind)
    {
        var rank = 0;
        foreach (var item in list)
        {
            rank++;
            if (!candidates.TryGetValue(item.Id, out var c)) candidates[item.Id] = c = new Candidate(item.Id);
            c.Score += weight / (RrfK + rank);
            c.Kinds.Add(kind);
        }
    }

    private async Task<(EmbeddingService.QueryEmbedding? Embedding, string? Notice)> EmbedQueryWithTimeoutAsync(string text, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, SettingLimits.SemanticTimeoutMin, SettingLimits.SemanticTimeoutMax)));
        try
        {
            var result = await embeddings.EmbedQueryAsync(text, timeout.Token);
            return result is null ? (null, "Semantische Suche derzeit nicht verfügbar (Ollama oder Embedding-Modell fehlt) – es wird klassisch gesucht.") : (result, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "Semantische Suche hat zu lange gedauert (Modell wird evtl. gerade geladen) – es wird klassisch gesucht.");
        }
    }

    private static async Task<(List<CatalogEntry> Types, List<CatalogEntry> Categories)> LoadCatalogsAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var types = new List<CatalogEntry>();
        var categories = new List<CatalogEntry>();
        await using var command = new NpgsqlCommand("SELECT 't', key, name, icon, color FROM document_types UNION ALL SELECT 'c', key, name, icon, color FROM categories", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var entry = new CatalogEntry(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
            (reader.GetString(0) == "t" ? types : categories).Add(entry);
        }
        return (types, categories);
    }

    private static async Task<List<(Guid Id, double Score, int Pages)>> PageMatchesAsync(NpgsqlConnection connection, string tsQuery, SearchFilter filter, CancellationToken ct)
    {
        var result = new List<(Guid, double, int)>();
        await using var command = new NpgsqlCommand($"""
            SELECT s.document_id, max(s.r) AS score, count(*)::int AS pages
            FROM (
                SELECT p.document_id, ts_rank_cd(p.search_vector, q) AS r
                FROM document_pages p
                JOIN documents d ON d.id = p.document_id
                CROSS JOIN to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) q
                WHERE p.search_vector @@ q AND {filter.Sql}
                LIMIT 5000
            ) s
            GROUP BY s.document_id
            ORDER BY score DESC
            LIMIT {CandidateLimit}
            """, connection);
        command.Parameters.AddWithValue("tsq", tsQuery);
        filter.ApplyTo(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add((reader.GetGuid(0), reader.GetFloat(1), reader.GetInt32(2)));
        return result;
    }

    private static async Task<List<Ranked>> DocumentMatchesAsync(NpgsqlConnection connection, string tsQuery, SearchFilter filter, CancellationToken ct)
    {
        var result = new List<Ranked>();
        await using var command = new NpgsqlCommand($"""
            SELECT d.id, ts_rank_cd(d.search_vector, q) AS score
            FROM documents d CROSS JOIN to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) q
            WHERE d.search_vector @@ q AND {filter.Sql}
            ORDER BY score DESC
            LIMIT {CandidateLimit}
            """, connection);
        command.Parameters.AddWithValue("tsq", tsQuery);
        filter.ApplyTo(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new Ranked(reader.GetGuid(0), reader.GetFloat(1)));
        return result;
    }

    private static async Task<List<(Guid Id, double Score, int Page, string Value)>> IdentifierMatchesAsync(NpgsqlConnection connection, ParsedQuery parsed, SearchFilter filter, CancellationToken ct)
    {
        var result = new List<(Guid, double, int, string)>();
        var q = IdentifierQuery.From(parsed);
        if (q.IsEmpty) return result;
        await using var command = new NpgsqlCommand($"""
            SELECT i.document_id,
                   max(CASE WHEN i.kind NOT IN ({(int)IdentifierKind.Amount}, {(int)IdentifierKind.Date}) AND i.normalized_value = ANY(@exact) THEN 3 ELSE 2 END) AS score,
                   min(i.page_number) AS page,
                   min(i.value) AS value
            FROM document_identifiers i
            JOIN documents d ON d.id = i.document_id
            WHERE ((i.kind NOT IN ({(int)IdentifierKind.Amount}, {(int)IdentifierKind.Date}) AND (i.normalized_value = ANY(@exact) OR i.normalized_value LIKE ANY(@like)))
                OR (i.kind = {(int)IdentifierKind.Amount} AND i.normalized_value = ANY(@amounts))
                OR (i.kind = {(int)IdentifierKind.Date} AND i.normalized_value = ANY(@dates)))
              AND EXISTS (SELECT 1 FROM document_pages p WHERE p.document_id = i.document_id AND p.page_number = i.page_number AND p.is_indexed)
              AND {filter.Sql}
            GROUP BY i.document_id
            ORDER BY score DESC, page
            LIMIT {CandidateLimit}
            """, connection);
        command.Parameters.AddWithValue("exact", q.Exact);
        command.Parameters.AddWithValue("like", q.Like);
        command.Parameters.AddWithValue("amounts", q.Amounts);
        command.Parameters.AddWithValue("dates", q.Dates);
        filter.ApplyTo(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3)));
        return result;
    }

    internal sealed record Expansion(bool Known, List<string> Terms, string? Best, double BestSimilarity);

    /// <summary>
    /// Setzt die Trigramm-Schwellen für die laufende Transaktion: <c>%</c> nutzt die eingestellte Schwelle, <c>&lt;%</c>
    /// (Wortteile, z. B. in zusammengesetzten Wörtern und Titeln) eine um 0,15 strengere – beim Standard 0,45 also 0,6,
    /// den PostgreSQL-Standard. So wirkt die Einstellung „Ähnlichkeitsschwelle“ auf beide Operatoren.
    /// </summary>
    internal static (string Similarity, string WordSimilarity) FuzzyThresholds(double threshold)
    {
        var similarity = Math.Clamp(threshold, 0.1, 0.95);
        var word = Math.Clamp(similarity + 0.15, 0.1, 0.95);
        return (similarity.ToString("0.###", CultureInfo.InvariantCulture), word.ToString("0.###", CultureInfo.InvariantCulture));
    }

    private static async Task ConfigureFuzzyAsync(NpgsqlConnection connection, double threshold, CancellationToken ct)
    {
        var (similarity, word) = FuzzyThresholds(threshold);
        await using var set = new NpgsqlCommand(
            "SELECT set_config('pg_trgm.similarity_threshold', @s, true), set_config('pg_trgm.word_similarity_threshold', @w, true)", connection);
        set.Parameters.AddWithValue("s", similarity);
        set.Parameters.AddWithValue("w", word);
        await set.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Ähnliche Begriffe aus dem Suchlexikon (Tippfehler, OCR-Fehler, Wortzusammensetzungen).</summary>
    private static async Task<Dictionary<string, Expansion>> ExpandAsync(NpgsqlConnection connection, ParsedQuery parsed, CancellationToken ct)
    {
        var words = parsed.PositiveTerms.Where(t => !t.IsPhrase).Select(t => t.Words[0].ToLowerInvariant())
            .Where(w => w.Length >= 4 && w.Count(char.IsLetter) >= 3).Distinct().Take(8).ToArray();
        var result = new Dictionary<string, Expansion>();
        if (words.Length == 0) return result;
        await using var command = new NpgsqlCommand("""
            SELECT w.word,
                   EXISTS (SELECT 1 FROM search_terms k WHERE k.term = w.word) AS known,
                   s.term, s.plain, s.score
            FROM unnest(@words) AS w(word)
            LEFT JOIN LATERAL (
                SELECT t.term, similarity(t.term, w.word) AS plain,
                       greatest(similarity(t.term, w.word), word_similarity(w.word, t.term) * 0.9) AS score
                FROM search_terms t
                WHERE (t.term % w.word OR w.word <% t.term) AND t.term <> w.word
                ORDER BY score DESC, t.document_count DESC
                LIMIT 8
            ) s ON true
            """, connection);
        command.Parameters.AddWithValue("words", words);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var word = reader.GetString(0);
            if (!result.TryGetValue(word, out var e)) result[word] = e = new Expansion(reader.GetBoolean(1), [], null, 0);
            if (reader.IsDBNull(2)) continue;
            var term = reader.GetString(2);
            var plain = reader.GetFloat(3);
            e.Terms.Add(term);
            if (plain > e.BestSimilarity) result[word] = e = e with { Best = term, BestSimilarity = plain };
        }
        return result;
    }

    internal static string? BuildSuggestion(ParsedQuery parsed, IReadOnlyDictionary<string, Expansion> expansions)
    {
        var changed = false;
        var parts = new List<string>();
        foreach (var clause in parsed.Clauses)
        {
            var term = clause.Alternatives[0];
            if (term.Excluded) continue;
            if (!term.IsPhrase && expansions.TryGetValue(term.Words[0].ToLowerInvariant(), out var e) && !e.Known && e.Best is not null)
            {
                parts.Add(e.Best);
                changed = true;
            }
            else parts.Add(term.Display);
        }
        return changed ? string.Join(' ', parts) : null;
    }

    private static async Task<List<Ranked>> FuzzyMatchesAsync(NpgsqlConnection connection, string tsQuery, string freeText, SearchFilter filter, CancellationToken ct)
    {
        var result = new List<Ranked>();
        await using var command = new NpgsqlCommand($"""
            SELECT u.id, max(u.score)::float8 AS score FROM (
                (SELECT p.document_id AS id, ts_rank_cd(p.search_vector, q) AS score
                 FROM document_pages p JOIN documents d ON d.id = p.document_id CROSS JOIN to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) q
                 WHERE p.search_vector @@ q AND {filter.Sql} LIMIT 5000)
                UNION ALL
                (SELECT d.id, ts_rank_cd(d.search_vector, q)
                 FROM documents d CROSS JOIN to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) q
                 WHERE d.search_vector @@ q AND {filter.Sql} LIMIT 2000)
                UNION ALL
                (SELECT d.id, word_similarity(@free, lower(d.title)) * 0.2
                 FROM documents d WHERE length(@free) >= 4 AND @free <% lower(d.title) AND {filter.Sql} LIMIT 200)
                UNION ALL
                (SELECT d.id, word_similarity(@free, lower(d.original_file_name)) * 0.2
                 FROM documents d WHERE length(@free) >= 4 AND @free <% lower(d.original_file_name) AND {filter.Sql} LIMIT 200)
            ) u
            GROUP BY u.id
            ORDER BY score DESC
            LIMIT {CandidateLimit}
            """, connection);
        command.Parameters.AddWithValue("tsq", tsQuery);
        command.Parameters.AddWithValue("free", freeText);
        filter.ApplyTo(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new Ranked(reader.GetGuid(0), reader.GetDouble(1)));
        return result;
    }

    private async Task<List<(Guid Id, double Similarity, int Page, string Text)>> SemanticMatchesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EmbeddingModelInfo model, float[] vector, SearchFilter filter, string chunkingKey, double minSimilarity, CancellationToken ct)
    {
        const int limit = 120;
        await embeddings.ConfigureVectorSearchAsync(connection, transaction, limit, ct);
        var chunks = new List<(Guid Id, double Similarity, int Page, string Text)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT e.document_id, 1 - (e.embedding::{model.CastType} <=> CAST(@q AS {model.CastType})) AS similarity, c.page_from, c.text
            FROM document_embeddings e
            JOIN document_chunks c ON c.id = e.chunk_id
            JOIN documents d ON d.id = e.document_id
            WHERE e.model_id = {model.Id} AND c.chunking_key = @chunkingKey AND {filter.Sql}
            ORDER BY e.embedding::{model.CastType} <=> CAST(@q AS {model.CastType})
            LIMIT {limit}
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("q", EmbeddingService.ToVectorLiteral(vector));
            command.Parameters.AddWithValue("chunkingKey", chunkingKey);
            filter.ApplyTo(command);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) chunks.Add((reader.GetGuid(0), reader.GetDouble(1), reader.GetInt32(2), reader.GetString(3)));
        }
        if (chunks.Count == 0) return chunks;
        var best = chunks.Max(c => c.Similarity);
        var cut = Math.Max(minSimilarity, best - SemanticRelativeBand);
        return chunks.Where(c => c.Similarity >= cut).GroupBy(c => c.Id).Select(g => g.OrderByDescending(c => c.Similarity).First())
            .OrderByDescending(c => c.Similarity).Take(CandidateLimit).ToList();
    }

    /// <summary>
    /// Kandidaten, die ein ausgeschlossener Begriff selbst finden würde: als Wort, Phrase oder Präfix, in der Zerlegung
    /// des Volltextindex (z. B. <c>SW-2024-031877</c> → „sw“, „-2024“, „-031877“; E-Mail-Adressen als Ganzes) oder als
    /// dieselbe Kennung, derselbe Betrag bzw. dasselbe Datum. Mehrteilige Begriffe werden nie in Einzelwörter zerlegt.
    /// </summary>
    private static async Task<HashSet<Guid>> ExcludedAsync(NpgsqlConnection connection, Guid[] ids, ParsedQuery parsed, CancellationToken ct)
    {
        var result = new HashSet<Guid>();
        var config = DmsDbContext.TextSearchConfig;
        await using var command = new NpgsqlCommand { Connection = connection };
        var queries = new List<string>();
        if (TsQueryBuilder.BuildAny(parsed.ExcludedTerms) is { } tsq)
        {
            queries.Add($"to_tsquery('{config}', @tsq)");
            command.Parameters.AddWithValue("tsq", tsq);
        }
        var raw = parsed.ExcludedRawTerms.Distinct(StringComparer.OrdinalIgnoreCase).Take(SearchQueryParser.MaxTerms).ToList();
        for (var i = 0; i < raw.Count; i++)
        {
            queries.Add($"phraseto_tsquery('{config}', @raw{i})");
            command.Parameters.AddWithValue($"raw{i}", raw[i]);
        }
        var conditions = new List<string>();
        if (queries.Count > 0)
            conditions.Add("d.search_vector @@ x.q OR EXISTS (SELECT 1 FROM document_pages p WHERE p.document_id = d.id AND p.search_vector @@ x.q)");
        var identifiers = IdentifierQuery.ForExclusion(parsed.ExcludedRawTerms);
        if (!identifiers.IsEmpty)
        {
            conditions.Add($"""
                EXISTS (SELECT 1 FROM document_identifiers i WHERE i.document_id = d.id
                        AND EXISTS (SELECT 1 FROM document_pages p WHERE p.document_id = i.document_id AND p.page_number = i.page_number AND p.is_indexed)
                        AND ((i.kind NOT IN ({(int)IdentifierKind.Amount}, {(int)IdentifierKind.Date}) AND i.normalized_value = ANY(@exact))
                          OR (i.kind = {(int)IdentifierKind.Amount} AND i.normalized_value = ANY(@amounts))
                          OR (i.kind = {(int)IdentifierKind.Date} AND i.normalized_value = ANY(@dates))))
                """);
            command.Parameters.AddWithValue("exact", identifiers.Exact);
            command.Parameters.AddWithValue("amounts", identifiers.Amounts);
            command.Parameters.AddWithValue("dates", identifiers.Dates);
        }
        if (conditions.Count == 0) return result;
        command.CommandText = $"""
            SELECT d.id FROM documents d CROSS JOIN (SELECT {(queries.Count > 0 ? string.Join(" || ", queries) : "NULL::tsquery")} AS q) x
            WHERE d.id = ANY(@ids) AND ({string.Join(" OR ", conditions)})
            """;
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetGuid(0));
        return result;
    }

    private static async Task<List<Candidate>> OrderAsync(NpgsqlConnection connection, List<Candidate> candidates, SearchSort sort, CancellationToken ct)
    {
        if (candidates.Count == 0) return candidates;
        var info = new Dictionary<Guid, (DateOnly? Date, DateTimeOffset Imported, string Title)>();
        await using (var command = new NpgsqlCommand("SELECT id, document_date, imported_at, title FROM documents WHERE id = ANY(@ids)", connection))
        {
            command.Parameters.AddWithValue("ids", candidates.Select(c => c.Id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                info[reader.GetGuid(0)] = (reader.IsDBNull(1) ? null : reader.GetFieldValue<DateOnly>(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3));
        }
        var existing = candidates.Where(c => info.ContainsKey(c.Id)).ToList();
        return sort switch
        {
            SearchSort.DateDesc => existing.OrderByDescending(c => info[c.Id].Date ?? DateOnly.MinValue).ThenByDescending(c => c.Score).ToList(),
            SearchSort.DateAsc => existing.OrderBy(c => info[c.Id].Date ?? DateOnly.MaxValue).ThenByDescending(c => c.Score).ToList(),
            SearchSort.ImportedDesc => existing.OrderByDescending(c => info[c.Id].Imported).ToList(),
            SearchSort.TitleAsc => existing.OrderBy(c => info[c.Id].Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => existing.OrderByDescending(c => c.Score).ThenByDescending(c => info[c.Id].Date ?? DateOnly.MinValue).ToList(),
        };
    }

    private static async Task<SearchResponse> BrowseAsync(NpgsqlConnection connection, SearchRequest request, SearchFilter filter, Stopwatch watch, CancellationToken ct)
    {
        var order = (request.Sort ?? SearchSort.DateDesc) switch
        {
            SearchSort.DateAsc => "d.document_date ASC NULLS LAST, d.imported_at ASC",
            SearchSort.ImportedDesc => "d.imported_at DESC",
            SearchSort.TitleAsc => "lower(d.title) ASC, d.imported_at DESC",
            SearchSort.Relevance or SearchSort.DateDesc => "d.document_date DESC NULLS LAST, d.imported_at DESC",
            _ => "d.imported_at DESC",
        };
        var ids = new List<Candidate>();
        var total = 0;
        await using (var command = new NpgsqlCommand($"""
            SELECT d.id, count(*) OVER () AS total FROM documents d
            WHERE {filter.Sql}
            ORDER BY {order}
            OFFSET @offset LIMIT @limit
            """, connection))
        {
            filter.ApplyTo(command);
            command.Parameters.AddWithValue("offset", (request.Page - 1) * request.PageSize);
            command.Parameters.AddWithValue("limit", request.PageSize);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(new Candidate(reader.GetGuid(0)));
                total = (int)reader.GetInt64(1);
            }
        }
        if (ids.Count == 0 && request.Page > 1)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM documents d WHERE {filter.Sql}", connection);
            filter.ApplyTo(count);
            total = (int)(long)(await count.ExecuteScalarAsync(ct))!;
        }
        var hits = await LoadHitsAsync(connection, ids, null, ct);
        var facets = await FacetsAsync(connection, filter.Sql, filter.ApplyTo, ct);
        return new SearchResponse(request.Query ?? string.Empty, hits, total, request.Page, request.PageSize, null, false, null, facets, [], watch.ElapsedMilliseconds);
    }

    private static async Task<List<SearchHit>> LoadHitsAsync(NpgsqlConnection connection, List<Candidate> items, string? highlightQuery, CancellationToken ct)
    {
        if (items.Count == 0) return [];
        var ids = items.Select(i => i.Id).ToArray();
        var snippets = new Dictionary<Guid, List<SearchSnippet>>();
        var bestPages = new Dictionary<Guid, int>();
        if (highlightQuery is not null)
        {
            await using var command = new NpgsqlCommand($"""
                SELECT x.document_id, x.page_number, ts_headline('{DmsDbContext.TextSearchConfig}', x.text, q, @options)
                FROM (
                    SELECT p.document_id, p.page_number, p.text, q,
                           row_number() OVER (PARTITION BY p.document_id ORDER BY ts_rank_cd(p.search_vector, q) DESC, p.page_number) AS rn
                    FROM document_pages p CROSS JOIN to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) q
                    WHERE p.document_id = ANY(@ids) AND p.search_vector @@ q
                ) x
                WHERE x.rn <= 3
                ORDER BY x.document_id, x.rn
                """, connection);
            command.Parameters.AddWithValue("tsq", highlightQuery);
            command.Parameters.AddWithValue("ids", ids);
            command.Parameters.AddWithValue("options", HeadlineOptions);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                var page = reader.GetInt32(1);
                if (!snippets.TryGetValue(id, out var list)) snippets[id] = list = [];
                if (list.Count == 0) bestPages[id] = page;
                list.Add(new SearchSnippet(page, HighlightToHtml(reader.GetString(2))));
            }
        }

        var hits = new Dictionary<Guid, SearchHit>();
        await using (var command = new NpgsqlCommand("""
            SELECT d.id, d.title, d.original_file_name, t.name, t.icon, t.color, c.name, c.color, d.document_date, k.name,
                   d.thumbnail_path IS NOT NULL, d.status, d.ai_status, d.review_status, d.tax_relevance, d.amount_gross, d.currency,
                   d.page_count, d.format, d.imported_at, d.summary,
                   coalesce((SELECT json_agg(json_build_object('name', g.name, 'color', g.color) ORDER BY g.name)
                             FROM document_tags x JOIN tags g ON g.id = x.tag_id WHERE x.document_id = d.id), '[]'::json)::text
            FROM documents d
            LEFT JOIN document_types t ON t.id = d.document_type_id
            LEFT JOIN categories c ON c.id = d.category_id
            LEFT JOIN correspondents k ON k.id = d.correspondent_id
            WHERE d.id = ANY(@ids)
            """, connection))
        {
            command.Parameters.AddWithValue("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                var candidate = items.First(i => i.Id == id);
                var list = snippets.GetValueOrDefault(id) ?? [];
                int? bestPage = bestPages.TryGetValue(id, out var bp) ? bp : candidate.IdentifierPage ?? candidate.SemanticPage;
                if (list.Count == 0)
                {
                    if (candidate.IdentifierValue is not null)
                        list.Add(new SearchSnippet(candidate.IdentifierPage, $"Kennung <mark>{Encode(candidate.IdentifierValue)}</mark>"));
                    if (candidate.SemanticText is not null)
                        list.Add(new SearchSnippet(candidate.SemanticPage, Encode(TextNormalizer.Truncate(Collapse(candidate.SemanticText), 260))));
                    if (list.Count == 0 && !reader.IsDBNull(20))
                        list.Add(new SearchSnippet(null, Encode(TextNormalizer.Truncate(Collapse(reader.GetString(20)), 260))));
                }
                var tags = JsonSerializer.Deserialize<List<SearchTag>>(reader.GetString(21), JsonSerializerOptions.Web) ?? [];
                hits[id] = new SearchHit(
                    id, reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateOnly>(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                    tags, reader.GetBoolean(10), bestPage, Math.Max(candidate.MatchingPages, list.Count(s => s.Page is not null)), list,
                    candidate.Kinds.ToList(), candidate.Score,
                    (DocumentStatus)reader.GetInt32(11), (AiStatus)reader.GetInt32(12), (ReviewStatus)reader.GetInt32(13), (TaxRelevance)reader.GetInt32(14),
                    reader.IsDBNull(15) ? null : reader.GetDecimal(15), reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.GetInt32(17), (FileFormat)reader.GetInt32(18), reader.GetFieldValue<DateTimeOffset>(19));
            }
        }
        return items.Where(i => hits.ContainsKey(i.Id)).Select(i => hits[i.Id]).ToList();
    }

    private static async Task<SearchFacets> FacetsAsync(NpgsqlConnection connection, string scope, Action<NpgsqlCommand> bind, CancellationToken ct)
    {
        var types = new List<FacetValue>();
        var categories = new List<FacetValue>();
        var years = new List<FacetValue>();
        var tags = new List<FacetValue>();
        await using var command = new NpgsqlCommand($"""
            WITH scope AS (SELECT d.id, d.document_type_id, d.category_id, d.document_date FROM documents d WHERE {scope})
            (SELECT 't' AS kind, t.key, t.name, count(*)::int AS n FROM scope s JOIN document_types t ON t.id = s.document_type_id GROUP BY t.key, t.name ORDER BY n DESC LIMIT 20)
            UNION ALL
            (SELECT 'c', c.key, c.name, count(*)::int AS n FROM scope s JOIN categories c ON c.id = s.category_id GROUP BY c.key, c.name ORDER BY n DESC LIMIT 20)
            UNION ALL
            (SELECT 'y', extract(year FROM s.document_date)::int::text, extract(year FROM s.document_date)::int::text, count(*)::int AS n
             FROM scope s WHERE s.document_date IS NOT NULL GROUP BY 2 ORDER BY 2 DESC LIMIT 30)
            UNION ALL
            (SELECT 'g', g.name_key, g.name, count(*)::int AS n FROM scope s JOIN document_tags x ON x.document_id = s.id JOIN tags g ON g.id = x.tag_id
             GROUP BY g.name_key, g.name ORDER BY n DESC LIMIT 15)
            """, connection);
        bind(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var value = new FacetValue(reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
            (reader.GetString(0) switch { "t" => types, "c" => categories, "y" => years, _ => tags }).Add(value);
        }
        return new SearchFacets(types, categories, years, tags);
    }

    /// <summary>Wandelt eine ts_headline-Ausgabe sicher in HTML um: erst alles kodieren, dann nur die eigenen Marker ersetzen.</summary>
    internal static string HighlightToHtml(string headline) =>
        Encode(Collapse(headline)).Replace(MarkStart, "<mark>", StringComparison.Ordinal).Replace(MarkEnd, "</mark>", StringComparison.Ordinal);

    internal static string Encode(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }

    private static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
