using System.Globalization;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Dms.Infrastructure.Processing;

/// <summary>Chunk-Parameter; der Schlüssel kennzeichnet Chunks, damit eine geänderte Segmentierung erkannt wird.</summary>
public sealed record Chunking(int Size, int Overlap)
{
    public string Key => $"c{Size}-o{Overlap}-v2";

    public static Chunking From(SearchSettings search)
    {
        var size = Math.Clamp(search.ChunkSize, SettingLimits.ChunkSizeMin, SettingLimits.ChunkSizeMax);
        var overlap = Math.Clamp(search.ChunkOverlap, 0, size / 2);
        return new Chunking(size, overlap);
    }
}

public sealed record IndexStats(int Pages, int Chunks, int Identifiers, int Characters, int LowConfidencePages, string? Language, TextQuality Quality);

/// <summary>
/// Schreibt Seiten, Chunks, Kennungen und Suchlexikon eines Dokuments. Der Volltextindex der Seiten wird von PostgreSQL
/// als generierte Spalte gepflegt; der Dokumentindex (Titel, Absender, Tags, Pfade) wird separat aktualisiert.
/// </summary>
public sealed class DocumentIndexer(NpgsqlDataSource dataSource, SettingsService settingsService, ILogger<DocumentIndexer> logger)
{
    private const int MaxTermsPerDocument = 6000;
    private const int MaxIdentifiersPerDocument = 2000;

    public async Task<IndexStats> IndexAsync(DmsDbContext db, Document document, IReadOnlyList<ExtractedPage> extracted, CancellationToken ct)
    {
        var pages = extracted
            .Where(p => p.PageNumber > 0)
            .GroupBy(p => p.PageNumber).Select(g => g.First())
            .OrderBy(p => p.PageNumber)
            .ToList();
        var firstIndexing = !await db.Pages.AnyAsync(p => p.DocumentId == document.Id, ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Pages.Where(p => p.DocumentId == document.Id).ExecuteDeleteAsync(ct);
        await db.Chunks.Where(c => c.DocumentId == document.Id).ExecuteDeleteAsync(ct);
        await db.Identifiers.Where(i => i.DocumentId == document.Id).ExecuteDeleteAsync(ct);

        var lowConfidencePages = pages.Count(p => OcrQualityRules.IsLowConfidence(p.Source, p.OcrConfidence));
        foreach (var page in pages)
        {
            var text = TextNormalizer.CleanExtractedText(page.Text);
            var quality = TextQualityAnalyzer.Analyze(text);
            db.Pages.Add(new DocumentPage
            {
                DocumentId = document.Id,
                PageNumber = page.PageNumber,
                Text = text,
                Source = text.Length == 0 && page.Source != PageTextSource.Ocr ? PageTextSource.None : page.Source,
                Quality = quality.Quality,
                OcrConfidence = page.OcrConfidence is { } c ? Math.Round(c, 1) : null,
                IsIndexed = !OcrQualityRules.IsLowConfidence(page.Source, page.OcrConfidence),
                CharCount = text.Length,
                WordCount = quality.Words,
                Language = text.Length >= 200 ? LanguageDetector.Detect(text) : null,
            });
        }

        var indexablePageTexts = pages.Where(p => !OcrQualityRules.IsLowConfidence(p.Source, p.OcrConfidence))
            .Select(p => new PageText(p.PageNumber, TextNormalizer.CleanExtractedText(p.Text))).ToList();
        var totalChars = indexablePageTexts.Sum(p => p.Text.Length);
        var chunking = Chunking.From((await settingsService.GetAsync(ct)).Search);
        var chunks = AddChunks(db, document.Id, indexablePageTexts, chunking);

        var identifiers = IdentifierExtractor.Extract(indexablePageTexts)
            .GroupBy(i => (i.Kind, i.NormalizedValue)).Select(g => g.First())
            .Take(MaxIdentifiersPerDocument).ToList();
        foreach (var identifier in identifiers)
        {
            db.Identifiers.Add(new DocumentIdentifier
            {
                DocumentId = document.Id,
                Kind = identifier.Kind,
                Value = TextNormalizer.Truncate(identifier.Value, 200, string.Empty),
                NormalizedValue = TextNormalizer.Truncate(identifier.NormalizedValue, 200, string.Empty),
                PageNumber = identifier.PageNumber,
            });
        }

        var allText = string.Join("\n", indexablePageTexts.Select(p => p.Text));
        var overall = TextQualityAnalyzer.Analyze(allText.Length > 200_000 ? allText[..200_000] : allText);
        var language = LanguageDetector.Detect(allText.Length > 8000 ? allText[..8000] : allText);
        document.PageCount = Math.Max(document.PageCount, pages.Count == 0 ? 0 : pages.Max(p => p.PageNumber));
        document.Language = language;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        await UpdateLexiconAsync(allText, firstIndexing, ct);
        await RefreshSearchVectorAsync(db, document, ct);
        return new IndexStats(pages.Count, chunks.Count, identifiers.Count, totalChars, lowConfidencePages, language, overall.Quality);
    }

    /// <summary>
    /// Baut nur die Chunks aus den gespeicherten Seiten neu auf (z. B. nach Änderung von Chunk-Größe oder Overlap).
    /// Zugehörige Embeddings werden per Fremdschlüssel mitgelöscht. Liefert die Anzahl neuer Chunks.
    /// </summary>
    public async Task<int> RechunkAsync(DmsDbContext db, Guid documentId, CancellationToken ct)
    {
        var chunking = Chunking.From((await settingsService.GetAsync(ct)).Search);
        var pages = await db.Pages.AsNoTracking().Where(p => p.DocumentId == documentId && p.IsIndexed).OrderBy(p => p.PageNumber)
            .Select(p => new PageText(p.PageNumber, p.Text)).ToListAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Chunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);
        var chunks = AddChunks(db, documentId, pages, chunking);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return chunks.Count;
    }

    public async Task<string> CurrentChunkingKeyAsync(CancellationToken ct) =>
        Chunking.From((await settingsService.GetAsync(ct)).Search).Key;

    private static IReadOnlyList<TextChunk> AddChunks(DmsDbContext db, Guid documentId, IReadOnlyList<PageText> pages, Chunking chunking)
    {
        var chunks = TextChunker.Chunk(pages, chunking.Size, chunking.Overlap);
        foreach (var chunk in chunks)
        {
            db.Chunks.Add(new DocumentChunk
            {
                DocumentId = documentId,
                ChunkIndex = chunk.Index,
                PageFrom = chunk.PageFrom,
                PageTo = chunk.PageTo,
                Text = chunk.Text,
                ChunkingKey = chunking.Key,
            });
        }
        return chunks;
    }

    /// <summary>Aktualisiert den gewichteten Dokumentindex (Titel/Dateiname/Absender = A, Typ/Kategorie/Zusammenfassung/Tags = B, Notizen/Pfade = C).</summary>
    public async Task RefreshSearchVectorAsync(Guid documentId, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(SearchVectorSql("d.id = @id"), connection);
        command.Parameters.AddWithValue("id", documentId);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Variante für ein im Kontext verfolgtes Dokument, das danach noch gespeichert wird. Das UPDATE ändert die
    /// Zeilenversion (xmin, Concurrency-Token); ohne Nachführen würde das nächste SaveChanges an der eigenen
    /// Index-Aktualisierung scheitern. Nachgeführt wird nur, wenn die Zeile seit dem Laden unverändert war –
    /// echte Konflikte (z. B. gleichzeitige Bearbeitung in der Oberfläche) werden so weiterhin erkannt.
    /// Ungespeicherte Änderungen am Dokument fließen nicht in den Index ein; vorher speichern.
    /// </summary>
    public async Task RefreshSearchVectorAsync(DmsDbContext db, Document document, CancellationToken ct)
    {
        var entry = db.Entry(document);
        if (entry.State is EntityState.Detached or EntityState.Added)
        {
            await RefreshSearchVectorAsync(document.Id, ct);
            return;
        }

        var version = entry.Property(d => d.Version);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = SearchVectorSql("d.id = @id AND d.xmin = @version") + " RETURNING d.xmin";
            command.Parameters.Add(new NpgsqlParameter("id", document.Id));
            command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Xid) { Value = version.OriginalValue });
            if (await command.ExecuteScalarAsync(ct) is uint current)
            {
                version.OriginalValue = current;
                version.CurrentValue = current;
                return;
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        await RefreshSearchVectorAsync(document.Id, ct);
    }

    /// <summary>Sammelvariante, z. B. nach Umbenennen eines Absenders, Tags, Typs oder einer Kategorie.</summary>
    public async Task<int> RefreshSearchVectorsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        if (documentIds.Count == 0) return 0;
        var total = 0;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        foreach (var batch in documentIds.Chunk(500))
        {
            await using var command = new NpgsqlCommand(SearchVectorSql("d.id = ANY(@ids)"), connection);
            command.Parameters.AddWithValue("ids", batch);
            command.CommandTimeout = 300;
            total += await command.ExecuteNonQueryAsync(ct);
        }
        return total;
    }

    private static string SearchVectorSql(string where) => $"""
            UPDATE documents d SET search_vector =
                setweight(to_tsvector('{DmsDbContext.TextSearchConfig}', coalesce(d.title, '')), 'A') ||
                setweight(to_tsvector('{DmsDbContext.TextSearchConfig}', regexp_replace(coalesce(d.original_file_name, ''), '[_.\-]+', ' ', 'g')), 'A') ||
                setweight(to_tsvector('{DmsDbContext.TextSearchConfig}', coalesce((SELECT c.name FROM correspondents c WHERE c.id = d.correspondent_id), '')), 'A') ||
                setweight(to_tsvector('{DmsDbContext.TextSearchConfig}',
                    coalesce((SELECT t.name FROM document_types t WHERE t.id = d.document_type_id), '') || ' ' ||
                    coalesce((SELECT k.name FROM categories k WHERE k.id = d.category_id), '') || ' ' ||
                    coalesce(d.summary, '') || ' ' || coalesce(d.recipient, '') || ' ' ||
                    coalesce((SELECT string_agg(t.name, ' ') FROM document_tags x JOIN tags t ON t.id = x.tag_id WHERE x.document_id = d.id), '')), 'B') ||
                setweight(to_tsvector('{DmsDbContext.TextSearchConfig}',
                    coalesce(d.notes, '') || ' ' ||
                    coalesce((SELECT string_agg(f.value, ' ') FROM document_metadata f WHERE f.document_id = d.id AND f.value IS NOT NULL AND length(f.value) < 200), '') || ' ' ||
                    regexp_replace(coalesce((SELECT string_agg(l.relative_path, ' ') FROM document_locations l WHERE l.document_id = d.id), ''), '[_./\-]+', ' ', 'g')), 'C')
            WHERE {where}
            """;

    /// <summary>Ergänzt das Suchlexikon (Grundlage für Tippfehlertoleranz und „Meinten Sie …?“).</summary>
    private async Task UpdateLexiconAsync(string text, bool countDocument, CancellationToken ct)
    {
        var terms = ExtractTerms(text);
        if (terms.Length == 0) return;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(ct);
                await using var command = new NpgsqlCommand(countDocument
                    ? "INSERT INTO search_terms (term, document_count) SELECT t, 1 FROM unnest(@terms) AS t ORDER BY t ON CONFLICT (term) DO UPDATE SET document_count = search_terms.document_count + 1"
                    : "INSERT INTO search_terms (term, document_count) SELECT t, 1 FROM unnest(@terms) AS t ORDER BY t ON CONFLICT (term) DO NOTHING", connection);
                command.Parameters.AddWithValue("terms", terms);
                await command.ExecuteNonQueryAsync(ct);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure && attempt < 3)
            {
                await Task.Delay(Random.Shared.Next(50, 300), ct);
            }
            catch (PostgresException ex)
            {
                logger.LogDebug("Suchlexikon konnte nicht aktualisiert werden: {Message}", ex.Message);
                return;
            }
        }
    }

    internal static string[] ExtractTerms(string text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        var span = text.AsSpan();
        var start = -1;
        for (var i = 0; i <= span.Length; i++)
        {
            var isWordChar = i < span.Length && char.IsLetterOrDigit(span[i]);
            if (isWordChar)
            {
                if (start < 0) start = i;
                continue;
            }
            if (start >= 0)
            {
                var length = i - start;
                if (length is >= 3 and <= 48)
                {
                    var word = span.Slice(start, length);
                    var letters = 0;
                    foreach (var c in word) if (char.IsLetter(c)) letters++;
                    // Reine Zahlen und Zeichensalat (überwiegend Ziffern) gehören nicht ins Lexikon.
                    if (letters >= Math.Max(3, length * 2 / 3)) terms.Add(word.ToString().ToLower(CultureInfo.InvariantCulture));
                }
                start = -1;
                if (terms.Count >= MaxTermsPerDocument) break;
            }
        }
        var result = terms.ToArray();
        Array.Sort(result, StringComparer.Ordinal);
        return result;
    }
}
