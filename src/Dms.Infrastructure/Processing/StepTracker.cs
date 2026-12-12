using System.Diagnostics;
using System.Text.Json;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Dms.Infrastructure.Processing;

/// <summary>Protokolliert den Status je Verarbeitungsschritt und Dokument (Tabelle document_steps).</summary>
public static class StepTracker
{
    public static async Task<bool> IsCurrentAsync(DmsDbContext db, Guid documentId, PipelineStep step, CancellationToken ct) =>
        await db.Steps.AnyAsync(s => s.DocumentId == documentId && s.Step == step && s.Status == StepStatus.Succeeded
                                     && s.PipelineVersion >= PipelineVersions.For(step), ct);

    public static async Task<DocumentStep> StartAsync(DmsDbContext db, Guid documentId, PipelineStep step, CancellationToken ct)
    {
        var entity = await db.Steps.FirstOrDefaultAsync(s => s.DocumentId == documentId && s.Step == step, ct);
        if (entity is null)
        {
            entity = new DocumentStep { DocumentId = documentId, Step = step };
            db.Steps.Add(entity);
        }
        entity.Status = StepStatus.Running;
        entity.StartedAt = DateTimeOffset.UtcNow;
        entity.FinishedAt = null;
        entity.DurationMs = null;
        entity.Message = null;
        entity.PipelineVersion = PipelineVersions.For(step);
        await db.SaveChangesAsync(ct);
        return entity;
    }

    public static void Finish(DocumentStep entity, StepStatus status, string? engine = null, string? engineVersion = null, string? message = null, object? details = null)
    {
        entity.Status = status;
        entity.FinishedAt = DateTimeOffset.UtcNow;
        entity.DurationMs = entity.StartedAt is { } started ? (int)Math.Min(int.MaxValue, (entity.FinishedAt.Value - started).TotalMilliseconds) : null;
        entity.Engine = engine ?? entity.Engine;
        entity.EngineVersion = engineVersion ?? entity.EngineVersion;
        entity.Message = message is { Length: > 2000 } ? message[..2000] : message;
        if (details is not null) entity.Details = JsonSerializer.Serialize(details, JsonSerializerOptions.Web);
    }

    /// <summary>Setzt einen Schritt direkt auf ein Ergebnis (ohne vorherigen Start).</summary>
    public static async Task RecordAsync(DmsDbContext db, Guid documentId, PipelineStep step, StepStatus status, string? engine, string? engineVersion,
        string? message, long durationMs, CancellationToken ct, object? details = null)
    {
        var entity = await db.Steps.FirstOrDefaultAsync(s => s.DocumentId == documentId && s.Step == step, ct);
        if (entity is null)
        {
            entity = new DocumentStep { DocumentId = documentId, Step = step };
            db.Steps.Add(entity);
        }
        entity.PipelineVersion = PipelineVersions.For(step);
        entity.StartedAt = DateTimeOffset.UtcNow.AddMilliseconds(-durationMs);
        Finish(entity, status, engine, engineVersion, message, details);
    }

    public static long Elapsed(Stopwatch stopwatch) => stopwatch.ElapsedMilliseconds;
}
