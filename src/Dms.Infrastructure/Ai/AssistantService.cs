using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Core.Search;
using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Ai;

public sealed record AssistantTurn(string Role, string Content);

public sealed record AssistantRequest(string Question, IReadOnlyList<AssistantTurn>? History = null, IReadOnlyList<Guid>? DocumentIds = null);

public sealed record AssistantSource(int Number, Guid DocumentId, string Title, int? Page, string Excerpt, DateOnly? DocumentDate, string? Correspondent, string Retrieval);

public sealed record AssistantAnalyticsRow(Guid DocumentId, string Title, DateOnly? DocumentDate, decimal? Amount, string? Currency, string? Correspondent);

public sealed record AssistantAnalytics(
    string Kind,
    int Count,
    IReadOnlyDictionary<string, decimal> Sums,
    int WithoutAmount,
    IReadOnlyList<string> AppliedFilters,
    IReadOnlyList<AssistantAnalyticsRow> Documents,
    bool Truncated);

/// <summary>Ereignis im NDJSON-Antwortstrom des Assistenten (<c>sources</c>, <c>analytics</c>, <c>delta</c>, <c>notice</c>, <c>done</c>, <c>error</c>).</summary>
public sealed record AssistantEvent(
    string Type,
    string? Text = null,
    IReadOnlyList<AssistantSource>? Sources = null,
    AssistantAnalytics? Analytics = null,
    string? Model = null,
    long? DurationMs = null,
    int? PromptTokens = null,
    int? EvalTokens = null);

/// <summary>
/// Dokumentenassistent (nur lesend): Auswertungsfragen (Summen, Anzahlen) werden deterministisch per SQL beantwortet,
/// alle anderen Fragen per Retrieval-Augmented Generation über lokale Textabschnitte mit Quellenangaben.
/// Ohne Ollama werden die gefundenen Fundstellen ausgegeben.
/// </summary>
public sealed class AssistantService(
    NpgsqlDataSource dataSource,
    SettingsService settingsService,
    OllamaClient ollama,
    ModelResolver resolver,
    EmbeddingService embeddings,
    TimeProvider time,
    ILogger<AssistantService> logger)
{
    public const int MaxQuestionLength = 2000;

    /// <summary>Höchstzahl der Dokumente, auf die eine Frage eingeschränkt werden kann (Seite, Sammelaktion und API).</summary>
    public const int MaxScopeDocuments = 100;
    private const int ChunkCandidates = 30;
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    internal sealed record Retrieved(long ChunkId, Guid DocumentId, int PageFrom, int PageTo, string Text, string Retrieval);

    internal sealed record SourceDocument(string Title, DateOnly? Date, string? Correspondent, string? Type);

    public async IAsyncEnumerable<AssistantEvent> AskAsync(AssistantRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var question = (request.Question ?? string.Empty).Trim();
        if (question.Length == 0)
        {
            yield return new AssistantEvent("error", "Bitte eine Frage eingeben.");
            yield break;
        }
        if (question.Length > MaxQuestionLength) question = question[..MaxQuestionLength];
        var watch = Stopwatch.StartNew();
        var settings = await settingsService.GetAsync(ct);
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var scope = request.DocumentIds is { Count: > 0 } ids ? ids.Distinct().Take(MaxScopeDocuments).ToArray() : null;

        var intent = AnalyticsQuestionParser.Parse(question, today);
        if (intent.Kind != AnalyticsKind.None && scope is null)
        {
            var analytics = await RunAnalyticsAsync(intent, ct);
            yield return new AssistantEvent("analytics", Analytics: analytics);
            yield return new AssistantEvent("delta", DescribeAnalytics(analytics, intent));
            yield return new AssistantEvent("done", Model: "Datenbankauswertung", DurationMs: watch.ElapsedMilliseconds);
            yield break;
        }

        var aiEnabled = settings.Ai.Enabled;
        var retrieved = await RetrieveAsync(question, scope, aiEnabled && settings.Search.SemanticEnabled,
            Math.Clamp(settings.Ai.AssistantMaxSources, SettingLimits.AssistantSourcesMin, SettingLimits.AssistantSourcesMax),
            Chunking.From(settings.Search).Key, ct);
        var documents = await LoadDocumentsAsync(retrieved.Select(r => r.DocumentId).Distinct().ToArray(), ct);
        var sources = retrieved.Select((r, i) =>
        {
            var doc = documents.GetValueOrDefault(r.DocumentId) ?? new SourceDocument("Dokument", null, null, null);
            return new AssistantSource(i + 1, r.DocumentId, doc.Title, r.PageFrom > 0 ? r.PageFrom : null, Excerpt(r.Text), doc.Date, doc.Correspondent, r.Retrieval);
        }).ToList();
        yield return new AssistantEvent("sources", Sources: sources);

        if (sources.Count == 0)
        {
            yield return new AssistantEvent("delta", "Dazu habe ich in den Dokumenten keine passenden Stellen gefunden. Versuchen Sie andere Begriffe oder die Suche.");
            yield return new AssistantEvent("done", DurationMs: watch.ElapsedMilliseconds);
            yield break;
        }

        string? unavailable = null;
        string? model = null;
        if (!aiEnabled) unavailable = "KI-Funktionen sind deaktiviert – es werden nur die gefundenen Fundstellen angezeigt.";
        else if (!await ollama.IsAvailableAsync(ct)) unavailable = "Ollama ist nicht erreichbar – es werden nur die gefundenen Fundstellen angezeigt.";
        else
        {
            var models = await resolver.ResolveAsync(ct);
            model = models.Chat;
            if (model is null) unavailable = (models.Problem ?? "Kein Sprachmodell verfügbar.") + " Es werden nur die gefundenen Fundstellen angezeigt.";
        }
        if (unavailable is not null || model is null)
        {
            yield return new AssistantEvent("notice", unavailable);
            yield return new AssistantEvent("done", DurationMs: watch.ElapsedMilliseconds);
            yield break;
        }

        var messages = BuildMessages(question, request.History, retrieved, documents, today);
        var promptTokensEstimate = messages.Sum(m => TokenEstimator.Estimate(m.Content));
        var ollamaSettings = settings.Ollama;
        var modelContext = (await resolver.ResolveAsync(ct)).Details(model)?.ContextLength ?? ollamaSettings.MaxContextWindow;
        var needed = (promptTokensEstimate + 1536 + 2047) / 2048 * 2048;
        var contextWindow = Math.Clamp(needed, ollamaSettings.ContextWindow, Math.Max(ollamaSettings.ContextWindow, Math.Min(ollamaSettings.MaxContextWindow, modelContext)));

        var stream = ollama.ChatStreamAsync(new ChatRequest(model, messages) { Temperature = 0.2, ContextWindow = contextWindow, MaxTokens = 1500 }, ct);
        await using var enumerator = stream.GetAsyncEnumerator(ct);
        var filter = new ThinkFilter();
        int? promptTokens = null, evalTokens = null;
        while (true)
        {
            ChatChunk chunk;
            string? failure = null;
            try
            {
                if (!await enumerator.MoveNextAsync()) break;
                chunk = enumerator.Current;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OllamaException or HttpRequestException or OperationCanceledException)
            {
                logger.LogWarning(ex, "Assistent: Modellantwort fehlgeschlagen.");
                if (ex is OllamaModelMissingException) resolver.Invalidate();
                failure = ex is OllamaUnavailableException or OllamaTimeoutException or OllamaModelMissingException ? ex.Message : "Die Modellantwort ist fehlgeschlagen: " + ex.Message;
                chunk = new ChatChunk(null, true);
            }
            if (failure is not null)
            {
                yield return new AssistantEvent("error", failure + " Die Fundstellen oben sind weiterhin gültig.");
                yield break;
            }
            var text = filter.Push(chunk.Delta);
            if (text.Length > 0) yield return new AssistantEvent("delta", text);
            if (chunk.Done)
            {
                promptTokens = chunk.PromptTokens;
                evalTokens = chunk.EvalTokens;
                if (chunk.DoneReason == "length") yield return new AssistantEvent("notice", "Die Antwort wurde wegen der Längenbegrenzung abgeschnitten.");
                break;
            }
        }
        var rest = filter.Flush();
        if (rest.Length > 0) yield return new AssistantEvent("delta", rest);
        logger.LogDebug("Assistent: {Sources} Quellen, Modell {Model}, {Ms} ms.", sources.Count, model, watch.ElapsedMilliseconds);
        yield return new AssistantEvent("done", Model: model, DurationMs: watch.ElapsedMilliseconds, PromptTokens: promptTokens, EvalTokens: evalTokens);
    }

    internal static List<ChatMessage> BuildMessages(string question, IReadOnlyList<AssistantTurn>? history, IReadOnlyList<Retrieved> retrieved,
        IReadOnlyDictionary<Guid, SourceDocument> documents, DateOnly today)
    {
        var messages = new List<ChatMessage>
        {
            new("system", PromptLibrary.Assistant.Render(new Dictionary<string, string> { ["today"] = today.ToString("dd.MM.yyyy", German) })),
        };
        foreach (var turn in (history ?? []).TakeLast(6))
        {
            var role = turn.Role == "assistant" ? "assistant" : "user";
            if (!string.IsNullOrWhiteSpace(turn.Content)) messages.Add(new ChatMessage(role, PromptSafety.Limit(turn.Content.Trim(), 2000)));
        }
        var sb = new StringBuilder();
        sb.AppendLine("Quellen:");
        for (var i = 0; i < retrieved.Count; i++)
        {
            var r = retrieved[i];
            var doc = documents.GetValueOrDefault(r.DocumentId);
            var attributes = new StringBuilder($"nr=\"{i + 1}\" titel=\"{Attr(doc?.Title ?? "Dokument")}\"");
            if (r.PageFrom > 0) attributes.Append($" seite=\"{(r.PageTo > r.PageFrom ? $"{r.PageFrom}-{r.PageTo}" : r.PageFrom)}\"");
            if (doc?.Date is { } date) attributes.Append($" datum=\"{date.ToString("dd.MM.yyyy", German)}\"");
            if (doc?.Correspondent is { } correspondent) attributes.Append($" absender=\"{Attr(correspondent)}\"");
            if (doc?.Type is { } type) attributes.Append($" typ=\"{Attr(type)}\"");
            var body = PromptSafety.EncloseDocument(r.Text.Trim(), "quelle");
            sb.AppendLine(body.Replace("<quelle>", $"<quelle {attributes}>", StringComparison.Ordinal));
        }
        sb.AppendLine();
        sb.Append("Frage: ").AppendLine(question);
        messages.Add(new ChatMessage("user", sb.ToString()));
        return messages;
    }

    private static string Attr(string value) => value.Replace("\"", "'", StringComparison.Ordinal).Replace("<", "‹", StringComparison.Ordinal).Replace(">", "›", StringComparison.Ordinal);

    private static string Excerpt(string text)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return TextNormalizer.Truncate(collapsed, 400);
    }

    /// <summary>Hybride Abschnittssuche: Volltext (ODER-verknüpfte Begriffe mit Präfix) und – falls verfügbar – Vektorsuche, kombiniert per RRF.</summary>
    private async Task<List<Retrieved>> RetrieveAsync(string question, Guid[]? scope, bool semantic, int maxSources, string chunkingKey, CancellationToken ct)
    {
        var scores = new Dictionary<long, (Retrieved Item, double Score)>();
        void Fuse(IEnumerable<Retrieved> list)
        {
            var rank = 0;
            foreach (var item in list)
            {
                rank++;
                var add = 1.0 / (Search.SearchService.RrfK + rank);
                scores[item.ChunkId] = scores.TryGetValue(item.ChunkId, out var existing)
                    ? (existing.Item with { Retrieval = existing.Item.Retrieval == item.Retrieval ? item.Retrieval : "Volltext + Bedeutung" }, existing.Score + add)
                    : (item, add);
            }
        }

        var semanticTask = semantic ? SemanticChunksAsync(question, scope, ct) : Task.FromResult(new List<Retrieved>());
        Fuse(await LexicalChunksAsync(question, scope, chunkingKey, ct));
        Fuse(await semanticTask);

        var result = new List<Retrieved>();
        var perDocument = new Dictionary<Guid, int>();
        foreach (var (item, _) in scores.Values.OrderByDescending(v => v.Score))
        {
            if (perDocument.GetValueOrDefault(item.DocumentId) >= 3) continue;
            perDocument[item.DocumentId] = perDocument.GetValueOrDefault(item.DocumentId) + 1;
            result.Add(item);
            if (result.Count >= maxSources) break;
        }
        return result;
    }

    private async Task<List<Retrieved>> SemanticChunksAsync(string question, Guid[]? scope, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var query = await embeddings.EmbedQueryAsync(question, timeout.Token);
            if (query is null) return [];
            var hits = await embeddings.SearchChunksAsync(query.Model, query.Vector, ChunkCandidates, scope, ct);
            var best = hits.Count == 0 ? 0 : hits.Max(h => h.Similarity);
            return hits.Where(h => h.Similarity >= Math.Max(0.3, best - 0.3))
                .Select(h => new Retrieved(h.ChunkId, h.DocumentId, h.PageFrom, h.PageTo, h.Text, "Bedeutung")).ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex) when (ex is OllamaException or HttpRequestException or NpgsqlException)
        {
            logger.LogDebug(ex, "Assistent: semantische Suche nicht verfügbar.");
            return [];
        }
    }

    /// <summary>Volltextsuche über Abschnitte: Kandidatendokumente per Seiten-/Dokumentindex, dann Ranking der Abschnitte.</summary>
    private async Task<List<Retrieved>> LexicalChunksAsync(string question, Guid[]? scope, string chunkingKey, CancellationToken ct)
    {
        var words = SearchQueryParser.SplitWords(question).Select(TsQueryBuilder.Sanitize).Where(w => w.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToList();
        if (words.Count == 0) return [];
        var tsq = string.Join(" | ", words.Select(w => w.Length >= 5 ? $"'{w}':*" : $"'{w}'"));
        var result = new List<Retrieved>();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand($"""
            WITH q AS (SELECT to_tsquery('{DmsDbContext.TextSearchConfig}', @tsq) AS q),
            docs AS (
                SELECT x.document_id, max(x.r) AS r FROM (
                    (SELECT p.document_id, ts_rank_cd(p.search_vector, q.q, 1) AS r
                     FROM document_pages p JOIN documents d ON d.id = p.document_id, q
                     WHERE numnode(q.q) > 0 AND p.search_vector @@ q.q AND d.deleted_at IS NULL AND (@scope::uuid[] IS NULL OR d.id = ANY(@scope))
                     ORDER BY r DESC LIMIT 400)
                    UNION ALL
                    (SELECT d.id, ts_rank_cd(d.search_vector, q.q, 1) * 2
                     FROM documents d, q
                     WHERE numnode(q.q) > 0 AND d.search_vector @@ q.q AND d.deleted_at IS NULL AND (@scope::uuid[] IS NULL OR d.id = ANY(@scope))
                     ORDER BY 2 DESC LIMIT 100)
                ) x GROUP BY x.document_id ORDER BY r DESC LIMIT 40
            )
            SELECT c.id, c.document_id, c.page_from, c.page_to, c.text,
                   ts_rank_cd(to_tsvector('{DmsDbContext.TextSearchConfig}', c.text), q.q, 1) + docs.r * 0.1 AS score
            FROM document_chunks c JOIN docs ON docs.document_id = c.document_id, q
            WHERE c.chunking_key = @chunkingKey AND to_tsvector('{DmsDbContext.TextSearchConfig}', c.text) @@ q.q
            ORDER BY score DESC
            LIMIT {ChunkCandidates}
            """, connection);
        command.Parameters.AddWithValue("tsq", tsq);
        command.Parameters.AddWithValue("chunkingKey", chunkingKey);
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)scope ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new Retrieved(reader.GetInt64(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4), "Volltext"));
        return result;
    }

    private async Task<Dictionary<Guid, SourceDocument>> LoadDocumentsAsync(Guid[] ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, SourceDocument>();
        if (ids.Length == 0) return result;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT d.id, d.title, d.document_date, k.name, t.name
            FROM documents d LEFT JOIN correspondents k ON k.id = d.correspondent_id LEFT JOIN document_types t ON t.id = d.document_type_id
            WHERE d.id = ANY(@ids)
            """, connection);
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetGuid(0)] = new SourceDocument(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
        return result;
    }

    /// <summary>Deterministische Auswertung (Summe/Anzahl) ohne Sprachmodell.</summary>
    public async Task<AssistantAnalytics> RunAnalyticsAsync(AnalyticsIntent intent, CancellationToken ct)
    {
        const int maxRows = 200;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var applied = new List<string>();
        var where = new StringBuilder("d.deleted_at IS NULL");
        await using var command = new NpgsqlCommand { Connection = connection };

        if (intent.Year is { } year)
        {
            where.Append(" AND (d.tax_year = @year OR (d.tax_year IS NULL AND d.document_date >= @from AND d.document_date < @to))");
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("from", new DateOnly(year, 1, 1));
            command.Parameters.AddWithValue("to", new DateOnly(year + 1, 1, 1));
            applied.Add($"Jahr {year}");
        }
        var structural = new List<string>();
        if (intent.CategoryKeys.Count > 0)
        {
            structural.Add("d.category_id IN (SELECT id FROM categories WHERE key = ANY(@cats))");
            command.Parameters.AddWithValue("cats", intent.CategoryKeys.ToArray());
            applied.Add("Kategorie " + string.Join(" / ", intent.CategoryKeys.Select(k => Catalog.Categories.FirstOrDefault(c => c.Key == k)?.Name ?? k)));
        }
        if (intent.DocumentTypeKeys.Count > 0)
        {
            structural.Add("d.document_type_id IN (SELECT id FROM document_types WHERE key = ANY(@types))");
            command.Parameters.AddWithValue("types", intent.DocumentTypeKeys.ToArray());
            applied.Add("Dokumenttyp " + string.Join(" / ", intent.DocumentTypeKeys.Select(k => Catalog.DocumentTypes.FirstOrDefault(c => c.Key == k)?.Name ?? k)));
        }
        if (intent.TaxCategoryKeys.Count > 0)
        {
            structural.Add("d.tax_category_key = ANY(@taxes)");
            command.Parameters.AddWithValue("taxes", intent.TaxCategoryKeys.ToArray());
            applied.Add("Steuerkategorie " + string.Join(" / ", intent.TaxCategoryKeys.Select(k => Catalog.TaxCategoryName(k) ?? k)));
        }
        if (structural.Count > 0) where.Append(" AND (").Append(string.Join(" OR ", structural)).Append(')');
        if (intent.TaxRelevantOnly)
        {
            where.Append($" AND d.tax_relevance IN ({(int)TaxRelevance.Potential}, {(int)TaxRelevance.Confirmed})");
            applied.Add("nur steuerrelevante Dokumente");
        }

        var keywords = await KnownKeywordsAsync(connection, intent.Keywords, ct);
        if (keywords.Count > 0)
        {
            var conditions = new List<string>();
            for (var i = 0; i < keywords.Count; i++)
            {
                conditions.Add($"(d.search_vector @@ to_tsquery('{DmsDbContext.TextSearchConfig}', @kw{i}) OR d.correspondent_id IN (SELECT id FROM correspondents WHERE name_key LIKE @kl{i}))");
                command.Parameters.AddWithValue($"kw{i}", $"'{TsQueryBuilder.Sanitize(keywords[i])}':*");
                command.Parameters.AddWithValue($"kl{i}", "%" + TextNormalizer.NameKey(keywords[i]) + "%");
            }
            where.Append(" AND (").Append(string.Join(" OR ", conditions)).Append(')');
            applied.Add("Stichwort " + string.Join(" oder ", keywords.Select(k => $"„{k}“")));
        }

        command.CommandText = $"""
            SELECT d.id, d.title, d.document_date, d.amount_gross, d.currency, k.name, count(*) OVER () AS total
            FROM documents d LEFT JOIN correspondents k ON k.id = d.correspondent_id
            WHERE {where}
            ORDER BY d.document_date DESC NULLS LAST, d.imported_at DESC
            LIMIT {maxRows}
            """;
        var rows = new List<AssistantAnalyticsRow>();
        var total = 0;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new AssistantAnalyticsRow(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
                total = (int)reader.GetInt64(6);
            }
        }

        var sums = new Dictionary<string, decimal>();
        var withoutAmount = 0;
        if (intent.Kind == AnalyticsKind.Sum && total > 0)
        {
            command.CommandText = $"""
                SELECT coalesce(upper(d.currency), 'EUR') AS currency, sum(d.amount_gross), count(*) FILTER (WHERE d.amount_gross IS NULL)
                FROM documents d WHERE {where}
                GROUP BY 1
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(1)) sums[reader.GetString(0)] = reader.GetDecimal(1);
                withoutAmount += (int)reader.GetInt64(2);
            }
        }
        return new AssistantAnalytics(intent.Kind == AnalyticsKind.Sum ? "sum" : "count", total, sums, withoutAmount, applied, rows, total > rows.Count);
    }

    /// <summary>Verwirft Stichwörter, die im Archiv nirgends vorkommen (Füllwörter, Tippfehler), damit sie das Ergebnis nicht leeren.</summary>
    private static async Task<List<string>> KnownKeywordsAsync(NpgsqlConnection connection, IReadOnlyList<string> keywords, CancellationToken ct)
    {
        var candidates = keywords.Select(TsQueryBuilder.Sanitize).Where(k => k.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        var result = new List<string>();
        if (candidates.Length == 0) return result;
        await using var command = new NpgsqlCommand($"""
            SELECT x.k FROM unnest(@keywords, @names) AS x(k, n)
            WHERE (numnode(to_tsquery('{DmsDbContext.TextSearchConfig}', quote_literal(x.k) || ':*')) > 0
                   AND EXISTS (SELECT 1 FROM documents d WHERE d.deleted_at IS NULL
                               AND d.search_vector @@ to_tsquery('{DmsDbContext.TextSearchConfig}', quote_literal(x.k) || ':*')))
               OR (length(x.n) >= 3 AND EXISTS (SELECT 1 FROM correspondents c WHERE c.name_key LIKE '%' || x.n || '%'))
            """, connection);
        command.Parameters.AddWithValue("keywords", candidates);
        command.Parameters.AddWithValue("names", candidates.Select(TextNormalizer.NameKey).ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(0));
        return result;
    }

    internal static string DescribeAnalytics(AssistantAnalytics a, AnalyticsIntent intent)
    {
        var sb = new StringBuilder();
        var filters = a.AppliedFilters.Count > 0 ? " (" + string.Join(", ", a.AppliedFilters) + ")" : string.Empty;
        if (a.Count == 0)
        {
            sb.Append($"Ich habe keine passenden Dokumente gefunden{filters}. ");
            sb.Append("Möglicherweise sind die Dokumente noch nicht klassifiziert oder anders kategorisiert – die Suche mit Filtern hilft weiter.");
            return sb.ToString();
        }
        if (a.Kind == "count")
        {
            sb.Append($"Es gibt **{a.Count.ToString("N0", German)}** passende Dokument{(a.Count == 1 ? "" : "e")}{filters}.");
        }
        else
        {
            var amounts = a.Sums.Count == 0 ? "keine erkannten Beträge"
                : string.Join(" und ", a.Sums.OrderByDescending(s => s.Key == "EUR").Select(s => FormatAmount(s.Value, s.Key)));
            sb.Append($"Summe der erkannten Bruttobeträge: **{amounts}** aus {a.Count.ToString("N0", German)} Dokument{(a.Count == 1 ? "" : "en")}{filters}.");
            if (a.WithoutAmount > 0)
                sb.Append($" Bei {a.WithoutAmount} Dokument{(a.WithoutAmount == 1 ? "" : "en")} wurde kein Betrag erkannt; diese sind nicht enthalten.");
        }
        sb.Append(" Die Zahl wurde direkt aus der Datenbank berechnet und hängt von der Qualität der Klassifizierung ab – bitte anhand der Liste prüfen.");
        if (intent.Keywords.Count > 0 && !a.AppliedFilters.Any(f => f.StartsWith("Stichwort", StringComparison.Ordinal)))
            sb.Append($" Nicht berücksichtigte Begriffe: {string.Join(", ", intent.Keywords)}.");
        return sb.ToString();
    }

    internal static string FormatAmount(decimal value, string currency) =>
        currency == "EUR" ? value.ToString("N2", German) + " €" : value.ToString("N2", German) + " " + currency;

    /// <summary>Entfernt einen führenden &lt;think&gt;-Block (falls ein Modell trotz <c>think=false</c> Gedanken ausgibt).</summary>
    internal sealed class ThinkFilter
    {
        private readonly StringBuilder _buffer = new();
        private bool _decided;
        private bool _inThink;

        public string Push(string? delta)
        {
            if (string.IsNullOrEmpty(delta)) return string.Empty;
            if (_decided && !_inThink) return delta;
            _buffer.Append(delta);
            var text = _buffer.ToString();
            if (!_decided)
            {
                var trimmed = text.TrimStart();
                if (trimmed.Length < 7 && "<think>".StartsWith(trimmed, StringComparison.Ordinal)) return string.Empty;
                _decided = true;
                _inThink = trimmed.StartsWith("<think>", StringComparison.Ordinal);
                if (!_inThink)
                {
                    _buffer.Clear();
                    return text;
                }
            }
            var end = text.IndexOf("</think>", StringComparison.Ordinal);
            if (end < 0) return string.Empty;
            _inThink = false;
            _buffer.Clear();
            return text[(end + "</think>".Length)..].TrimStart();
        }

        public string Flush()
        {
            var rest = _decided ? string.Empty : _buffer.ToString();
            _buffer.Clear();
            return rest;
        }
    }
}
