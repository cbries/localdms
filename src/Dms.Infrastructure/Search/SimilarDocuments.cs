using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Search;

public sealed record SimilarDocument(Guid Id, double Similarity);

public sealed partial class SearchService
{
    /// <summary>
    /// Inhaltlich ähnliche Dokumente: Der Mittelwert der Abschnittsvektoren eines Dokuments dient als Anfrage an den HNSW-Index.
    /// Benötigt nur vorhandene Embeddings (kein Ollama-Aufruf); ohne Semantik-Index ist das Ergebnis leer.
    /// </summary>
    public async Task<IReadOnlyList<SimilarDocument>> SimilarDocumentsAsync(Guid documentId, int limit, CancellationToken ct)
    {
        try
        {
            var model = await embeddings.GetActiveModelAsync(ct);
            if (model is null) return [];

            string? centroid;
            await using (var connection = await dataSource.OpenConnectionAsync(ct))
            await using (var command = new NpgsqlCommand(
                $"SELECT avg(e.embedding::{model.CastType})::text FROM document_embeddings e WHERE e.document_id = @id AND e.model_id = {model.Id}", connection))
            {
                command.Parameters.AddWithValue("id", documentId);
                centroid = await command.ExecuteScalarAsync(ct) as string;
            }
            var vector = ParseVector(centroid);
            if (vector is null || vector.Length != model.Dimensions) return [];

            var hits = await embeddings.SearchChunksAsync(model, vector, Math.Clamp(limit * 8, 40, 200), null, ct);
            return hits.Where(h => h.DocumentId != documentId)
                .GroupBy(h => h.DocumentId)
                .Select(g => new SimilarDocument(g.Key, g.Max(h => h.Similarity)))
                .Where(s => s.Similarity >= 0.35)
                .OrderByDescending(s => s.Similarity)
                .Take(limit)
                .ToList();
        }
        catch (NpgsqlException ex)
        {
            logger.LogWarning(ex, "Ähnliche Dokumente zu {DocumentId} konnten nicht ermittelt werden.", documentId);
            return [];
        }
    }

    internal static float[]? ParseVector(string? literal)
    {
        if (string.IsNullOrWhiteSpace(literal)) return null;
        var span = literal.AsSpan().Trim();
        if (span.Length < 2 || span[0] != '[' || span[^1] != ']') return null;
        span = span[1..^1];
        var values = new List<float>(1024);
        foreach (var range in span.Split(','))
        {
            if (!float.TryParse(span[range], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
            values.Add(value);
        }
        return values.ToArray();
    }
}
