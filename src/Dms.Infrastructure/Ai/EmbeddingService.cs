using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Ai;

/// <summary>Registriertes Embedding-Modell. Je Modell existiert ein partieller HNSW-Index mit fester Dimension.</summary>
public sealed record EmbeddingModelInfo(int Id, string Name, int Dimensions)
{
    /// <summary>pgvector indiziert <c>vector</c> bis 2000 Dimensionen, <c>halfvec</c> bis 4000; darüber wird exakt gesucht.</summary>
    public string CastType => Dimensions <= 2000 ? $"vector({Dimensions})" : Dimensions <= 4000 ? $"halfvec({Dimensions})" : $"vector({Dimensions})";
    public bool Indexed => Dimensions <= 4000;
    public string IndexName => $"ix_document_embeddings_hnsw_m{Id}";
}

public sealed record EmbeddingCoverage(string? ActiveModel, int Documents, int EmbeddedDocuments, long Embeddings);

/// <summary>
/// Embeddings für die semantische Suche und den Assistenten. Speicherung per Raw-SQL in <c>document_embeddings</c>
/// (pgvector), damit mehrere Modelle mit unterschiedlicher Dimension nebeneinander existieren können.
/// </summary>
public sealed class EmbeddingService(
    NpgsqlDataSource dataSource,
    IDbContextFactory<DmsDbContext> dbFactory,
    OllamaClient ollama,
    ModelResolver resolver,
    SettingsService settingsService,
    DocumentIndexer indexer,
    JobQueue queue,
    Notifier notifier,
    TimeProvider time,
    ILogger<EmbeddingService> logger)
{
    public const int BatchSize = 16;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private (string Name, EmbeddingModelInfo Info)? _cached;
    private bool? _iterativeScan;

    /// <summary>Modellabhängige Präfixe (z. B. nomic, e5), die laut Modellbeschreibung für Suche erforderlich sind.</summary>
    public static (string Document, string Query) Prefixes(string model)
    {
        var name = model.ToLowerInvariant();
        if (name.Contains("nomic-embed")) return ("search_document: ", "search_query: ");
        if (name.Contains("e5")) return ("passage: ", "query: ");
        if (name.Contains("mxbai-embed") || name.Contains("snowflake-arctic-embed"))
            return (string.Empty, "Represent this sentence for searching relevant passages: ");
        if (name.Contains("embeddinggemma")) return ("title: none | text: ", "task: search result | query: ");
        if (name.Contains("qwen3-embedding")) return (string.Empty, "Instruct: Given a search query, retrieve relevant passages from personal documents\nQuery: ");
        return (string.Empty, string.Empty);
    }

    public static string ToVectorLiteral(ReadOnlySpan<float> values)
    {
        var sb = new StringBuilder(values.Length * 10 + 2).Append('[');
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var v = values[i];
            sb.Append(float.IsFinite(v) ? v.ToString(CultureInfo.InvariantCulture) : "0");
        }
        return sb.Append(']').ToString();
    }

    /// <summary>Aktives, verfügbares Embedding-Modell (registriert inkl. Index) oder null.</summary>
    public async Task<EmbeddingModelInfo?> GetActiveModelAsync(CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        if (!settings.Ai.Enabled || !settings.Search.SemanticEnabled) return null;
        if (!await ollama.IsAvailableAsync(ct)) return await GetRegisteredActiveAsync(ct);
        var models = await resolver.ResolveAsync(ct);
        return models.Embedding is null ? null : await EnsureModelAsync(models.Embedding, ct);
    }

    private async Task<EmbeddingModelInfo?> GetRegisteredActiveAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.EmbeddingModels.AsNoTracking().FirstOrDefaultAsync(m => m.IsActive, ct);
        return row is null ? null : new EmbeddingModelInfo(row.Id, row.Name, row.Dimensions);
    }

    /// <summary>Registriert ein Modell (Dimension per Testaufruf), legt den Vektorindex an und markiert es als aktiv.</summary>
    public async Task<EmbeddingModelInfo> EnsureModelAsync(string model, CancellationToken ct)
    {
        if (_cached is { } c && c.Name == model) return c.Info;
        await _ensureLock.WaitAsync(ct);
        try
        {
            if (_cached is { } c2 && c2.Name == model) return c2.Info;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var row = await db.EmbeddingModels.FirstOrDefaultAsync(m => m.Name == model, ct);
            if (row is null)
            {
                var probe = await ollama.EmbedAsync(model, ["Dimension"], ct);
                if (probe.Length == 0 || probe[0].Length == 0) throw new InvalidOperationException($"Das Modell {model} liefert keine Embeddings.");
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO embedding_models (name, dimensions, is_active, created_at) VALUES ({model}, {probe[0].Length}, false, now()) ON CONFLICT (name) DO NOTHING", ct);
                row = await db.EmbeddingModels.FirstAsync(m => m.Name == model, ct);
                logger.LogInformation("Embedding-Modell {Model} registriert ({Dimensions} Dimensionen).", model, row.Dimensions);
            }
            var info = new EmbeddingModelInfo(row.Id, row.Name, row.Dimensions);
            if (info.Indexed)
            {
                var ops = info.Dimensions <= 2000 ? "vector_cosine_ops" : "halfvec_cosine_ops";
                // Nur Ganzzahlen aus der Datenbank werden eingesetzt (Index-DDL kann nicht parametrisiert werden).
                var ddl = $"CREATE INDEX IF NOT EXISTS {info.IndexName} ON document_embeddings USING hnsw ((embedding::{info.CastType}) {ops}) WHERE model_id = {info.Id}";
                try
                {
                    await db.Database.ExecuteSqlRawAsync(ddl, ct);
                }
                catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.UniqueViolation)
                {
                    // Ein anderer Prozess hat den Index gleichzeitig angelegt.
                }
            }
            if (!row.IsActive)
            {
                await db.EmbeddingModels.Where(m => m.IsActive && m.Id != row.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false), ct);
                await db.EmbeddingModels.Where(m => m.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, true), ct);
                logger.LogInformation("Embedding-Modell {Model} ist jetzt aktiv.", model);
            }
            _cached = (model, info);
            return info;
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    public void Invalidate() => _cached = null;

    /// <summary>
    /// Liefert ein Modell gleichen Namens plötzlich Vektoren anderer Länge, wurde es ersetzt (z. B. neu gezogen oder unter
    /// gleichem Namen neu angelegt). Die bisherigen Embeddings passen dann nicht mehr zu neuen Suchanfragen: Registrierung,
    /// Embeddings und Vektorindex werden entfernt; die Wartung reiht danach alle Dokumente neu ein.
    /// </summary>
    /// <returns>false, wenn ein erneuter Testaufruf die alte Dimension liefert (vorübergehende Störung, nichts verworfen).</returns>
    private async Task<bool> DiscardReplacedModelAsync(EmbeddingModelInfo model, CancellationToken ct)
    {
        var probe = await ollama.EmbedAsync(model.Name, ["Dimension"], ct);
        if (probe.Length != 1 || probe[0].Length == 0 || probe[0].Length == model.Dimensions) return false;
        await _ensureLock.WaitAsync(ct);
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using (var delete = new NpgsqlCommand("DELETE FROM embedding_models WHERE id = @id", connection))
            {
                delete.Parameters.AddWithValue("id", model.Id);
                if (await delete.ExecuteNonQueryAsync(ct) > 0)
                    logger.LogWarning("Das Embedding-Modell {Model} liefert jetzt {New} statt {Old} Dimensionen – es wurde ersetzt. Die bisherigen Embeddings wurden verworfen; alle Dokumente werden neu eingebettet.",
                        model.Name, probe[0].Length, model.Dimensions);
            }
            // Der Indexname enthält nur die Ganzzahl-ID aus der Datenbank (Index-DDL kann nicht parametrisiert werden).
            await using (var drop = new NpgsqlCommand($"DROP INDEX IF EXISTS {model.IndexName}", connection))
                await drop.ExecuteNonQueryAsync(ct);
            _cached = null;
        }
        finally
        {
            _ensureLock.Release();
        }
        await notifier.SettingsChangedAsync(ct);
        return true;
    }

    public async Task EmbedDocumentAsync(Guid documentId, bool force, Func<string, int?, Task>? report, CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null || document.DeletedAt is not null) return;

        if (!settings.Ai.Enabled || !settings.Search.SemanticEnabled)
        {
            await FinishWithoutEmbeddingAsync(db, document, AiStatus.Disabled, "Semantische Suche ist deaktiviert.", ct);
            return;
        }
        if (!await ollama.IsAvailableAsync(ct)) throw new DeferJobException(TimeSpan.FromMinutes(2), "Ollama ist nicht erreichbar – Embeddings werden später berechnet.");
        var models = await resolver.ResolveAsync(ct);
        if (models.Embedding is null)
        {
            await FinishWithoutEmbeddingAsync(db, document, AiStatus.Unavailable, models.EmbeddingProblem ?? "Kein Embedding-Modell verfügbar.", ct);
            return;
        }

        EmbeddingModelInfo model;
        try
        {
            model = await EnsureModelAsync(models.Embedding, ct);
        }
        catch (OllamaModelMissingException ex)
        {
            resolver.Invalidate();
            await FinishWithoutEmbeddingAsync(db, document, AiStatus.Unavailable, ex.Message, ct);
            return;
        }

        var chunkingKey = await indexer.CurrentChunkingKeyAsync(ct);
        if (await db.Chunks.AnyAsync(c => c.DocumentId == documentId && c.ChunkingKey != chunkingKey, ct))
            await indexer.RechunkAsync(db, documentId, ct);
        if (force)
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM document_embeddings WHERE document_id = {documentId} AND model_id = {model.Id}", ct);

        var step = await StepTracker.StartAsync(db, documentId, PipelineStep.Embed, ct);
        var watch = Stopwatch.StartNew();
        try
        {
            var missing = await LoadMissingChunksAsync(documentId, model.Id, ct);
            var prefix = Prefixes(model.Name).Document;
            var done = 0;
            foreach (var batch in missing.Chunk(BatchSize))
            {
                var vectors = await ollama.EmbedAsync(model.Name, batch.Select(c => prefix + c.Text).ToList(), ct);
                if (vectors.Length != batch.Length) throw new InvalidOperationException($"Ollama lieferte {vectors.Length} statt {batch.Length} Embeddings.");
                if (vectors.Any(v => v.Length != model.Dimensions))
                {
                    if (!await DiscardReplacedModelAsync(model, ct))
                        throw new InvalidOperationException($"Ollama lieferte für {model.Name} Embeddings unerwarteter Länge ({vectors[0].Length} statt {model.Dimensions}).");
                    const string replaced = "Das Embedding-Modell wurde ersetzt – die Embeddings werden mit dem neuen Modell berechnet.";
                    StepTracker.Finish(step, StepStatus.Pending, message: replaced);
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw new DeferJobException(TimeSpan.FromSeconds(10), replaced);
                }
                await InsertAsync(documentId, model.Id, batch, vectors, ct);
                done += batch.Length;
                if (report is not null && missing.Count > BatchSize) await report($"Embeddings {done}/{missing.Count}", (int)(done * 100.0 / missing.Count));
            }
            db.ChangeTracker.Clear();
            var doc = await db.Documents.FirstAsync(d => d.Id == documentId, ct);
            var tracked = await db.Steps.FirstAsync(s => s.Id == step.Id, ct);
            doc.EmbeddingStatus = AiStatus.Completed;
            doc.UpdatedAt = time.GetUtcNow();
            StepTracker.Finish(tracked, StepStatus.Succeeded, model.Name, $"{model.Dimensions}d/{chunkingKey}",
                missing.Count == 0 ? "Embeddings bereits vorhanden." : $"{missing.Count} Abschnitt(e) eingebettet.",
                new { chunks = missing.Count, model = model.Name, dimensions = model.Dimensions, ms = watch.ElapsedMilliseconds });
            DocumentLifecycle.MarkCompletedIfDone(doc);
            await db.SaveChangesAsync(ct);
            await notifier.DocumentChangedAsync(documentId, "embedded", (int)doc.Status, ct);
        }
        catch (OllamaUnavailableException ex)
        {
            StepTracker.Finish(step, StepStatus.Pending, message: ex.Message);
            await db.SaveChangesAsync(CancellationToken.None);
            throw new DeferJobException(TimeSpan.FromMinutes(2), ex.Message);
        }
        catch (OllamaModelMissingException ex)
        {
            resolver.Invalidate();
            Invalidate();
            db.ChangeTracker.Clear();
            var doc = await db.Documents.FirstAsync(d => d.Id == documentId, CancellationToken.None);
            await FinishWithoutEmbeddingAsync(db, doc, AiStatus.Unavailable, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DeferJobException)
        {
            try
            {
                db.ChangeTracker.Clear();
                var tracked = await db.Steps.FirstAsync(s => s.Id == step.Id, CancellationToken.None);
                StepTracker.Finish(tracked, StepStatus.Failed, message: ex.Message);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // Schrittstatus ist informativ.
            }
            throw;
        }
    }

    public async Task MarkFailedAsync(Guid documentId, string error, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null) return;
        document.EmbeddingStatus = AiStatus.Failed;
        await StepTracker.RecordAsync(db, documentId, PipelineStep.Embed, StepStatus.Failed, null, null, error, 0, ct);
        DocumentLifecycle.MarkCompletedIfDone(document);
        await db.SaveChangesAsync(ct);
        await notifier.DocumentChangedAsync(documentId, "embed-failed", (int)document.Status, ct);
    }

    private sealed record ChunkRow(long Id, string Text);

    private async Task<List<ChunkRow>> LoadMissingChunksAsync(Guid documentId, int modelId, CancellationToken ct)
    {
        var rows = new List<ChunkRow>();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT c.id, c.text FROM document_chunks c
            WHERE c.document_id = @d AND length(trim(c.text)) > 0
              AND NOT EXISTS (SELECT 1 FROM document_embeddings e WHERE e.chunk_id = c.id AND e.model_id = @m)
            ORDER BY c.chunk_index
            """, connection);
        command.Parameters.AddWithValue("d", documentId);
        command.Parameters.AddWithValue("m", modelId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new ChunkRow(reader.GetInt64(0), reader.GetString(1)));
        return rows;
    }

    private async Task InsertAsync(Guid documentId, int modelId, IReadOnlyList<ChunkRow> chunks, float[][] vectors, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var batch = new NpgsqlBatch(connection);
        for (var i = 0; i < chunks.Count; i++)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO document_embeddings (chunk_id, document_id, model_id, embedding, created_at)
                VALUES (@c, @d, @m, CAST(@v AS vector), now())
                ON CONFLICT (chunk_id, model_id) DO UPDATE SET embedding = EXCLUDED.embedding, created_at = now()
                """);
            command.Parameters.AddWithValue("c", chunks[i].Id);
            command.Parameters.AddWithValue("d", documentId);
            command.Parameters.AddWithValue("m", modelId);
            command.Parameters.AddWithValue("v", ToVectorLiteral(vectors[i]));
            batch.BatchCommands.Add(command);
        }
        try
        {
            await batch.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // Z. B. Modell zwischenzeitlich per Wartung entfernt: Zwischenspeicher verwerfen, der nächste Versuch registriert es neu.
            Invalidate();
            throw;
        }
    }

    public sealed record QueryEmbedding(EmbeddingModelInfo Model, float[] Vector);

    /// <summary>Embedding für eine Suchanfrage (mit modellspezifischem Präfix). Null, wenn semantische Suche nicht verfügbar ist.</summary>
    public async Task<QueryEmbedding?> EmbedQueryAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        try
        {
            var model = await GetActiveModelAsync(ct);
            if (model is null || !await ollama.IsAvailableAsync(ct)) return null;
            var vectors = await ollama.EmbedAsync(model.Name, [Prefixes(model.Name).Query + query.Trim()], ct);
            if (vectors.Length == 1 && vectors[0].Length == model.Dimensions) return new QueryEmbedding(model, vectors[0]);
            // Modell wurde womöglich ersetzt (andere Dimension): Registrierung beim nächsten Aufruf neu aus der Datenbank lesen.
            Invalidate();
            return null;
        }
        catch (Exception ex) when (ex is OllamaException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Semantische Suche nicht verfügbar – Rückfall auf klassische Suche.");
            return null;
        }
    }

    public sealed record ChunkHit(long ChunkId, Guid DocumentId, int PageFrom, int PageTo, string Text, double Similarity);

    /// <summary>Nächste Nachbarn per HNSW-Index (Kosinus). Optional auf bestimmte Dokumente eingeschränkt.</summary>
    public async Task<List<ChunkHit>> SearchChunksAsync(EmbeddingModelInfo model, float[] vector, int limit, IReadOnlyCollection<Guid>? documentIds, CancellationToken ct)
    {
        var hits = new List<ChunkHit>();
        var chunkingKey = await indexer.CurrentChunkingKeyAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ConfigureVectorSearchAsync(connection, transaction, limit, ct);
        var filter = documentIds is { Count: > 0 } ? "AND e.document_id = ANY(@ids)" : string.Empty;
        await using var command = new NpgsqlCommand($"""
            SELECT e.chunk_id, e.document_id, c.page_from, c.page_to, c.text, 1 - (e.embedding::{model.CastType} <=> CAST(@q AS {model.CastType})) AS similarity
            FROM document_embeddings e
            JOIN document_chunks c ON c.id = e.chunk_id
            JOIN documents d ON d.id = e.document_id AND d.deleted_at IS NULL
            WHERE e.model_id = {model.Id} AND c.chunking_key = @chunkingKey {filter}
            ORDER BY e.embedding::{model.CastType} <=> CAST(@q AS {model.CastType})
            LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("q", ToVectorLiteral(vector));
        command.Parameters.AddWithValue("chunkingKey", chunkingKey);
        command.Parameters.AddWithValue("limit", limit);
        if (filter.Length > 0) command.Parameters.AddWithValue("ids", documentIds!.ToArray());
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                hits.Add(new ChunkHit(reader.GetInt64(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4), reader.GetDouble(5)));
        }
        await transaction.CommitAsync(ct);
        return hits;
    }

    /// <summary>Setzt transaktionslokale HNSW-Parameter (Suchbreite, iterative Suche ab pgvector 0.8 für gefilterte Abfragen).</summary>
    public async Task ConfigureVectorSearchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int limit, CancellationToken ct)
    {
        var iterative = await SupportsIterativeScanAsync(connection, ct);
        await using var set = new NpgsqlCommand($"SET LOCAL hnsw.ef_search = {Math.Clamp(limit * 2, 40, 400)}" + (iterative ? "; SET LOCAL hnsw.iterative_scan = relaxed_order" : string.Empty), connection, transaction);
        await set.ExecuteNonQueryAsync(ct);
    }

    private async Task<bool> SupportsIterativeScanAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (_iterativeScan is { } known) return known;
        await using var command = new NpgsqlCommand("SELECT extversion FROM pg_extension WHERE extname = 'vector'", connection);
        var version = await command.ExecuteScalarAsync(ct) as string;
        _iterativeScan = Version.TryParse(version, out var v) && v >= new Version(0, 8, 0);
        return _iterativeScan.Value;
    }

    /// <summary>
    /// Prüft, ob das aufgelöste Embedding-Modell vom zuletzt aktiven abweicht oder Dokumente auf ein Modell warten,
    /// und reiht die betroffenen Dokumente neu ein. Wird von der Worker-Wartung aufgerufen.
    /// </summary>
    public async Task<int> SynchronizeAsync(CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        if (!settings.Ai.Enabled || !settings.Search.SemanticEnabled || !settings.Ai.AutoEmbed) return 0;
        if (!await ollama.IsAvailableAsync(ct)) return 0;
        var models = await resolver.ResolveAsync(ct);
        if (models.Embedding is null) return 0;
        var model = await EnsureModelAsync(models.Embedding, ct);

        var chunkingKey = await indexer.CurrentChunkingKeyAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Dokumente ohne vollständige Embeddings des aktiven Modells, mit veralteten Chunks oder wartend auf ein Modell.
        var candidates = await db.Database.SqlQuery<Guid>($"""
            SELECT d.id AS "Value" FROM documents d
            WHERE d.deleted_at IS NULL AND d.status IN ({(int)DocumentStatus.Searchable}, {(int)DocumentStatus.Completed})
              AND d.embedding_status IN ({(int)AiStatus.Pending}, {(int)AiStatus.Completed}, {(int)AiStatus.Unavailable}, {(int)AiStatus.Skipped})
              AND (
                    EXISTS (SELECT 1 FROM document_chunks c WHERE c.document_id = d.id AND c.chunking_key <> {chunkingKey})
                 OR EXISTS (SELECT 1 FROM document_chunks c WHERE c.document_id = d.id
                            AND NOT EXISTS (SELECT 1 FROM document_embeddings e WHERE e.chunk_id = c.id AND e.model_id = {model.Id}))
              )
              AND NOT EXISTS (SELECT 1 FROM processing_jobs j WHERE j.document_id = d.id AND j.type = {(int)JobType.Embed} AND j.status IN (0, 1))
            LIMIT 5000
            """).ToListAsync(ct);
        if (candidates.Count == 0) return 0;
        await db.Documents.Where(d => candidates.Contains(d.Id) && d.EmbeddingStatus != AiStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingStatus, AiStatus.Pending)
                .SetProperty(d => d.Status, d => d.Status == DocumentStatus.Completed ? DocumentStatus.Searchable : d.Status), ct);
        var enqueued = await queue.EnqueueManyAsync(candidates.Select(id => new EnqueueRequest(JobType.Embed, id, Priority: JobPriority.Background)).ToList(), ct);
        logger.LogInformation("{Count} Dokument(e) für Embeddings mit {Model} eingereiht.", enqueued, model.Name);
        return enqueued;
    }

    public async Task<EmbeddingCoverage> GetCoverageAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT name FROM embedding_models WHERE is_active LIMIT 1),
                   (SELECT count(*) FROM documents d WHERE d.deleted_at IS NULL AND d.status IN (2, 3))::int,
                   (SELECT count(DISTINCT e.document_id) FROM document_embeddings e JOIN embedding_models m ON m.id = e.model_id AND m.is_active)::int,
                   (SELECT count(*) FROM document_embeddings e JOIN embedding_models m ON m.id = e.model_id AND m.is_active)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new EmbeddingCoverage(null, 0, 0, 0);
        return new EmbeddingCoverage(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1),
            reader.IsDBNull(2) ? 0 : reader.GetInt32(2), reader.IsDBNull(3) ? 0 : reader.GetInt64(3));
    }

    /// <summary>
    /// Entfernt nicht mehr aktive Modelle samt Embeddings und Vektorindex (Speicher freigeben). Ein Statement: Die Embeddings
    /// folgen per ON DELETE CASCADE, und ein gleichzeitig wieder aktiviertes Modell bleibt unangetastet.
    /// </summary>
    /// <returns>Namen und Anzahl Embeddings der entfernten Modelle.</returns>
    public async Task<IReadOnlyList<(string Name, long Embeddings)>> PurgeInactiveModelsAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var removed = new List<(int Id, string Name, long Embeddings)>();
        await using (var command = new NpgsqlCommand("""
            WITH counts AS (SELECT model_id, count(*) AS n FROM document_embeddings GROUP BY model_id)
            DELETE FROM embedding_models m WHERE NOT m.is_active
            RETURNING m.id, m.name, coalesce((SELECT n FROM counts WHERE counts.model_id = m.id), 0)
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) removed.Add((reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2)));
        }
        foreach (var model in removed)
        {
            // Nur Ganzzahlen aus der Datenbank werden eingesetzt (Index-DDL kann nicht parametrisiert werden).
            await using var drop = new NpgsqlCommand($"DROP INDEX IF EXISTS ix_document_embeddings_hnsw_m{model.Id}", connection);
            await drop.ExecuteNonQueryAsync(ct);
            logger.LogInformation("Embedding-Modell {Model} mit {Count} Embeddings entfernt.", model.Name, model.Embeddings);
        }
        Invalidate();
        return removed.Select(m => (m.Name, m.Embeddings)).ToList();
    }

    /// <summary>Nicht mehr aktive Modelle mit der Anzahl ihrer Embeddings (für die Wartungsseite).</summary>
    public async Task<IReadOnlyList<(string Name, long Embeddings)>> ListInactiveModelsAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT m.name, (SELECT count(*) FROM document_embeddings e WHERE e.model_id = m.id)
            FROM embedding_models m WHERE NOT m.is_active ORDER BY m.name
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<(string Name, long Embeddings)>();
        while (await reader.ReadAsync(ct)) result.Add((reader.GetString(0), reader.GetInt64(1)));
        return result;
    }

    private async Task FinishWithoutEmbeddingAsync(DmsDbContext db, Document document, AiStatus status, string message, CancellationToken ct)
    {
        document.EmbeddingStatus = status;
        await StepTracker.RecordAsync(db, document.Id, PipelineStep.Embed, StepStatus.Skipped, null, null, message, 0, ct);
        DocumentLifecycle.MarkCompletedIfDone(document);
        await db.SaveChangesAsync(ct);
        await notifier.DocumentChangedAsync(document.Id, "embed-skipped", (int)document.Status, ct);
    }
}

public sealed class EmbedHandler(EmbeddingService service) : IJobHandler
{
    public JobType Type => JobType.Embed;

    public Task HandleAsync(JobExecutionContext context, CancellationToken ct) =>
        service.EmbedDocumentAsync(context.DocumentId, context.Force, (message, percent) => context.ReportAsync(message, percent, ct), ct);

    public Task OnFailedAsync(JobExecutionContext context, string error, CancellationToken ct) =>
        context.Job.DocumentId is { } id ? service.MarkFailedAsync(id, error, ct) : Task.CompletedTask;
}
