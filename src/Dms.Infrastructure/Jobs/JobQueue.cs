using System.Text.Json;
using Dms.Core.Domain;
using Dms.Core.Jobs;
using Dms.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Dms.Infrastructure.Jobs;

public sealed record EnqueueRequest(
    JobType Type,
    Guid? DocumentId = null,
    Guid? SourceId = null,
    int Priority = JobPriority.NewFile,
    object? Payload = null,
    string? DedupKey = null,
    TimeSpan? Delay = null,
    bool RepeatAfterRunning = false);

public sealed record LaneCounts(JobLane Lane, int Pending, int Running, int Failed);

public sealed record QueueSnapshot(IReadOnlyList<LaneCounts> Lanes, int CompletedLastHour, int FailedLastHour)
{
    public int Pending => Lanes.Sum(l => l.Pending);
    public int Running => Lanes.Sum(l => l.Running);
    public int Failed => Lanes.Sum(l => l.Failed);
}

/// <summary>
/// Persistente Job-Queue in PostgreSQL. Jobs werden mit FOR UPDATE SKIP LOCKED geclaimt und über Leases mit Heartbeat
/// abgesichert: stirbt ein Worker, werden seine Jobs nach Ablauf der Lease automatisch erneut eingeplant.
/// </summary>
public sealed class JobQueue(NpgsqlDataSource dataSource, IDbContextFactory<DmsDbContext> dbFactory, ILogger<JobQueue> logger)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(2);

    // Ein laufender Job hat seine Nutzdaten bereits geladen; die Markierung plant nach dessen Ende einen weiteren Lauf ein.
    private const string EnqueueSql = """
        INSERT INTO processing_jobs (type, lane, status, priority, document_id, source_id, payload, dedup_key, attempts, max_attempts,
                                     available_at, created_at, cancel_requested)
        VALUES (@type, @lane, 0, @priority, @document_id, @source_id, @payload, @dedup_key, 0, @max_attempts, now() + @delay, now(), false)
        ON CONFLICT (dedup_key) WHERE status IN (0, 1) DO UPDATE SET
            priority = GREATEST(processing_jobs.priority, EXCLUDED.priority),
            payload = CASE
                WHEN processing_jobs.status = 0 THEN processing_jobs.payload || EXCLUDED.payload
                WHEN @repeat_after_running THEN processing_jobs.payload || EXCLUDED.payload || '{"repeatAfterRunning":true}'::jsonb
                ELSE processing_jobs.payload END,
            available_at = CASE WHEN processing_jobs.status = 0 THEN LEAST(processing_jobs.available_at, EXCLUDED.available_at) ELSE processing_jobs.available_at END
        RETURNING id
        """;

    public async Task<long> EnqueueAsync(EnqueueRequest request, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = CreateEnqueueCommand(connection, request);
        var id = (long)(await command.ExecuteScalarAsync(ct))!;
        await NotifyAsync(connection, request.Type.Lane(), ct);
        return id;
    }

    /// <summary>Plant viele Jobs in einer Transaktion ein (z. B. beim Erstimport großer Archive).</summary>
    public async Task<int> EnqueueManyAsync(IReadOnlyCollection<EnqueueRequest> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0) return 0;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var count = 0;
        foreach (var chunk in requests.Chunk(500))
        {
            await using var batch = new NpgsqlBatch(connection, transaction);
            foreach (var request in chunk)
            {
                var command = CreateEnqueueCommand(connection, request);
                var batchCommand = new NpgsqlBatchCommand(command.CommandText);
                foreach (NpgsqlParameter parameter in command.Parameters) batchCommand.Parameters.Add(parameter.Clone());
                batch.BatchCommands.Add(batchCommand);
                await command.DisposeAsync();
            }
            await batch.ExecuteNonQueryAsync(ct);
            count += chunk.Length;
        }
        await transaction.CommitAsync(ct);
        foreach (var lane in requests.Select(r => r.Type.Lane()).Distinct()) await NotifyAsync(connection, lane, ct);
        return count;
    }

    private static NpgsqlCommand CreateEnqueueCommand(NpgsqlConnection connection, EnqueueRequest request)
    {
        var command = new NpgsqlCommand(EnqueueSql, connection);
        command.Parameters.AddWithValue("type", (int)request.Type);
        command.Parameters.AddWithValue("lane", (int)request.Type.Lane());
        command.Parameters.AddWithValue("priority", request.Priority);
        command.Parameters.AddWithValue("document_id", (object?)request.DocumentId ?? DBNull.Value);
        command.Parameters.AddWithValue("source_id", (object?)request.SourceId ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb)
        {
            Value = request.Payload is null ? "{}" : request.Payload as string ?? JsonSerializer.Serialize(request.Payload, JobPayload.JsonOptions),
        });
        command.Parameters.AddWithValue("dedup_key", NormalizeDedupKey(request.DedupKey ?? JobRules.DedupKey(request.Type, request.DocumentId, request.SourceId)));
        command.Parameters.AddWithValue("max_attempts", JobRules.DefaultMaxAttempts(request.Type));
        command.Parameters.AddWithValue("delay", request.Delay ?? TimeSpan.Zero);
        command.Parameters.AddWithValue("repeat_after_running", request.RepeatAfterRunning);
        return command;
    }

    /// <summary>Lange Schlüssel (tiefe Pfade) werden gekürzt und um einen Hash ergänzt, damit sie in die Spalte passen und eindeutig bleiben.</summary>
    internal static string NormalizeDedupKey(string key)
    {
        if (key.Length <= MaxDedupKeyLength) return key;
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        return key[..(MaxDedupKeyLength - 66)] + "#" + hash[..64];
    }

    private const int MaxDedupKeyLength = 300;

    private static async Task NotifyAsync(NpgsqlConnection connection, JobLane lane, CancellationToken ct)
    {
        await using var notify = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
        notify.Parameters.AddWithValue("channel", Channels.Jobs);
        notify.Parameters.AddWithValue("payload", ((int)lane).ToString());
        await notify.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Holt den nächsten fälligen Job einer Lane (höchste Priorität zuerst) und reserviert ihn per Lease.</summary>
    public async Task<ProcessingJob?> ClaimAsync(JobLane lane, string workerId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.Jobs.FromSqlRaw("""
            UPDATE processing_jobs SET status = 1, attempts = attempts + 1, started_at = now(), finished_at = NULL, locked_by = {0},
                   lease_expires_at = now() + {1}, heartbeat_at = now(), progress_message = NULL, progress_percent = NULL, cancel_requested = false,
                   payload = payload - 'repeatAfterRunning'
            WHERE id = (
                SELECT id FROM processing_jobs
                WHERE status = 0 AND lane = {2} AND available_at <= now()
                ORDER BY priority DESC, id
                FOR UPDATE SKIP LOCKED
                LIMIT 1)
            RETURNING *
            """, workerId, DefaultLease, (int)lane).AsNoTracking().ToListAsync(ct);
        return jobs.FirstOrDefault();
    }

    /// <summary>Verlängert die Lease. Liefert true, wenn der Job abgebrochen werden soll (Abbruch angefordert oder Lease verloren).</summary>
    public async Task<bool> HeartbeatAsync(long jobId, string workerId, string? progressMessage = null, int? progressPercent = null, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE processing_jobs SET heartbeat_at = now(), lease_expires_at = now() + @lease,
                   progress_message = COALESCE(@message, progress_message), progress_percent = COALESCE(@percent, progress_percent)
            WHERE id = @id AND locked_by = @worker AND status = 1
            RETURNING cancel_requested
            """, connection);
        command.Parameters.AddWithValue("lease", DefaultLease);
        command.Parameters.AddWithValue("message", (object?)progressMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("percent", (object?)progressPercent ?? DBNull.Value);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("worker", workerId);
        var result = await command.ExecuteScalarAsync(ct);
        return result is not bool cancel || cancel;
    }

    public Task CompleteAsync(long jobId, string workerId, int durationMs, CancellationToken ct = default) =>
        ExecuteAsync("""
            WITH updated AS (
                UPDATE processing_jobs SET
                    status = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN 0 ELSE 2 END,
                    finished_at = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN NULL ELSE now() END,
                    attempts = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN 0 ELSE attempts END,
                    available_at = now(), payload = payload - 'repeatAfterRunning',
                    duration_ms = @duration, locked_by = NULL, lease_expires_at = NULL, last_error = NULL,
                    progress_percent = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN NULL ELSE 100 END
                WHERE id = @id AND locked_by = @worker AND status = 1
                RETURNING document_id, type, status
            )
            UPDATE documents SET ai_status = 0, status = CASE WHEN status = 3 THEN 2 ELSE status END
            WHERE deleted_at IS NULL AND id IN (SELECT document_id FROM updated WHERE status = 0 AND type = 4)
            """, ct, ("id", jobId), ("worker", workerId), ("duration", durationMs));

    /// <summary>Fehlschlag: erneuter Versuch mit exponentiellem Backoff oder endgültig fehlgeschlagen.</summary>
    public async Task<bool> FailAsync(ProcessingJob job, string workerId, string error, bool permanent, int durationMs, CancellationToken ct = default)
    {
        var retryNormally = !permanent && job.Attempts < job.MaxAttempts;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE processing_jobs SET
                   status = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN 0 ELSE @status END,
                   attempts = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN 0 ELSE attempts END,
                   available_at = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN now() ELSE now() + @delay END,
                   finished_at = CASE WHEN @status = 3 AND NOT (payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested) THEN now() END,
                   last_error = @error, locked_by = NULL, lease_expires_at = NULL, duration_ms = @duration
            WHERE id = @id AND locked_by = @worker AND status = 1 RETURNING status, attempts
            """, connection);
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("worker", workerId);
        command.Parameters.AddWithValue("status", retryNormally ? (int)JobStatus.Pending : (int)JobStatus.Failed);
        command.Parameters.AddWithValue("delay", retryNormally ? JobRules.RetryDelay(job.Attempts) : TimeSpan.Zero);
        command.Parameters.AddWithValue("error", Truncate(error, 4000));
        command.Parameters.AddWithValue("duration", durationMs);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            logger.LogWarning("Job {JobId} gehört nicht mehr zu Worker {WorkerId}; der Fehlschlag wird nicht erneut eingetragen.", job.Id, workerId);
            return true;
        }
        var willRetry = reader.GetInt32(0) == (int)JobStatus.Pending;
        if (willRetry)
            logger.LogWarning("Job {JobId} ({Type}) fehlgeschlagen, neuer Versuch {Attempt}/{Max} folgt: {Error}", job.Id, JobRules.DisplayName(job.Type), reader.GetInt32(1) + 1, job.MaxAttempts, error);
        return willRetry;
    }

    /// <summary>Verschiebt einen Job ohne Fehlversuch zu zählen (z. B. Ollama nicht erreichbar, Verarbeitung pausiert).</summary>
    public Task DeferAsync(long jobId, string workerId, TimeSpan delay, string reason, CancellationToken ct = default) =>
        ExecuteAsync("""
            UPDATE processing_jobs SET status = 0, attempts = GREATEST(attempts - 1, 0), available_at = now() + @delay, last_error = @reason,
                   locked_by = NULL, lease_expires_at = NULL, started_at = NULL, progress_message = NULL, progress_percent = NULL
            WHERE id = @id AND locked_by = @worker
            """, ct, ("id", jobId), ("worker", workerId), ("delay", delay), ("reason", Truncate(reason, 1000)));

    public Task MarkCancelledAsync(long jobId, string workerId, CancellationToken ct = default) =>
        ExecuteAsync("""
            UPDATE processing_jobs SET status = 4, finished_at = now(), locked_by = NULL, lease_expires_at = NULL, last_error = 'Abgebrochen'
            WHERE id = @id AND locked_by = @worker
            """, ct, ("id", jobId), ("worker", workerId));

    /// <summary>Abbruch durch Benutzer: wartende Jobs sofort, laufende Jobs kooperativ beim nächsten Heartbeat.</summary>
    public Task<int> CancelAsync(long jobId, CancellationToken ct = default) =>
        ExecuteAsync("""
            UPDATE processing_jobs SET cancel_requested = (status = 1),
                   status = CASE WHEN status = 0 THEN 4 ELSE status END,
                   finished_at = CASE WHEN status = 0 THEN now() ELSE finished_at END
            WHERE id = @id AND status IN (0, 1)
            """, ct, ("id", jobId));

    public Task<int> CancelAllPendingAsync(JobLane? lane, CancellationToken ct = default) =>
        ExecuteAsync("UPDATE processing_jobs SET status = 4, finished_at = now(), last_error = 'Abgebrochen' WHERE status = 0 AND (@lane < 0 OR lane = @lane)",
            ct, ("lane", lane is null ? -1 : (int)lane));

    /// <summary>Plant fehlgeschlagene oder abgebrochene Jobs erneut ein (sofern nicht bereits ein gleichartiger Job aktiv ist).</summary>
    public Task<int> RetryAsync(long? jobId, CancellationToken ct = default) =>
        ExecuteAsync("""
            UPDATE processing_jobs j SET status = 0, attempts = 0, available_at = now(), last_error = NULL, cancel_requested = false,
                   finished_at = NULL, started_at = NULL, locked_by = NULL
            WHERE j.status IN (3, 4) AND (@id < 0 OR j.id = @id)
              AND NOT EXISTS (SELECT 1 FROM processing_jobs a WHERE a.dedup_key = j.dedup_key AND a.status IN (0, 1))
              AND j.id = (SELECT max(b.id) FROM processing_jobs b WHERE b.dedup_key = j.dedup_key AND b.status IN (3, 4))
            """, ct, ("id", jobId ?? -1));

    /// <summary>Gibt Jobs frei, deren Lease abgelaufen ist (Worker abgestürzt oder neu gestartet).</summary>
    public async Task<int> RecoverExpiredLeasesAsync(string? deadWorkerPrefix = null, string? currentWorkerId = null, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE processing_jobs SET
                status = CASE WHEN attempts >= max_attempts AND NOT (payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested) THEN 3 ELSE 0 END,
                finished_at = CASE WHEN attempts >= max_attempts AND NOT (payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested) THEN now() END,
                attempts = CASE WHEN payload @> '{"repeatAfterRunning":true}' AND NOT cancel_requested THEN 0 ELSE attempts END,
                last_error = 'Verarbeitung unterbrochen (Worker beendet oder nicht mehr erreichbar)',
                locked_by = NULL, lease_expires_at = NULL, available_at = now() + interval '5 seconds'
            WHERE status = 1 AND (lease_expires_at < now() OR (@prefix <> '' AND locked_by LIKE @prefix || '%' AND locked_by <> @current))
            RETURNING id, document_id, status
            """, connection);
        command.Parameters.AddWithValue("prefix", deadWorkerPrefix ?? string.Empty);
        command.Parameters.AddWithValue("current", currentWorkerId ?? string.Empty);
        var failedDocuments = new List<Guid>();
        var recovered = 0;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                recovered++;
                if (!reader.IsDBNull(1) && reader.GetInt32(2) == (int)JobStatus.Failed) failedDocuments.Add(reader.GetGuid(1));
            }
        }
        if (failedDocuments.Count > 0)
        {
            await using var update = new NpgsqlCommand("""
                UPDATE documents SET status = 4, error_message = 'Verarbeitung wiederholt abgebrochen – bitte erneut starten.', updated_at = now()
                WHERE id = ANY(@ids) AND status IN (0, 1)
                """, connection);
            update.Parameters.AddWithValue("ids", failedDocuments.ToArray());
            await update.ExecuteNonQueryAsync(ct);
        }
        if (recovered > 0) logger.LogWarning("{Count} unterbrochene Jobs wurden wieder freigegeben.", recovered);
        return recovered;
    }

    public async Task<int> PurgeAsync(TimeSpan retention, CancellationToken ct = default) =>
        await ExecuteAsync("""
            DELETE FROM processing_jobs
            WHERE (status IN (2, 4) AND finished_at < now() - @retention)
               OR (status = 3 AND finished_at < now() - @retention * 3)
            """, ct, ("retention", retention));

    public async Task<QueueSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT lane,
                   count(*) FILTER (WHERE status = 0),
                   count(*) FILTER (WHERE status = 1),
                   count(*) FILTER (WHERE status = 3)
            FROM processing_jobs WHERE status IN (0, 1, 3) GROUP BY lane;
            SELECT count(*) FILTER (WHERE status = 2), count(*) FILTER (WHERE status = 3)
            FROM processing_jobs WHERE finished_at > now() - interval '1 hour';
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lanes = Enum.GetValues<JobLane>().ToDictionary(l => l, l => new LaneCounts(l, 0, 0, 0));
        while (await reader.ReadAsync(ct))
        {
            var lane = (JobLane)reader.GetInt32(0);
            lanes[lane] = new LaneCounts(lane, (int)reader.GetInt64(1), (int)reader.GetInt64(2), (int)reader.GetInt64(3));
        }
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        return new QueueSnapshot(lanes.Values.OrderBy(l => l.Lane).ToList(), (int)reader.GetInt64(0), (int)reader.GetInt64(1));
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
