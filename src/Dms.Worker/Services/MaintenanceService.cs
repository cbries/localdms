using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Npgsql;

namespace Dms.Worker.Services;

/// <summary>
/// Wartung: abgelaufene Job-Leases freigeben, KI-/Embedding-Rückstände nachholen (z. B. nachdem ein Modell installiert wurde),
/// Aufbewahrungsfristen durchsetzen und temporäre Dateien entfernen.
/// </summary>
public sealed class MaintenanceService(
    NpgsqlDataSource dataSource,
    JobQueue queue,
    DocumentCommands commands,
    EmbeddingService embeddings,
    SettingsService settingsService,
    FileStore store,
    StartupGate gate,
    WorkerSignals signals,
    TimeProvider time,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BacklogInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    internal static readonly TimeSpan TempMaxAge = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var started = time.GetUtcNow();
        // Erst nach dem Startscan nachholen; Aufräumen nicht direkt beim Start (schneller Neustart).
        var nextBacklog = started + TimeSpan.FromMinutes(2);
        var nextCleanup = started + TimeSpan.FromMinutes(5);
        while (await NextAsync(stoppingToken) is { } requested)
        {
            await RunSafeAsync("Job-Leases prüfen", ct => queue.RecoverExpiredLeasesAsync(ct: ct), stoppingToken);
            var now = time.GetUtcNow();
            if (requested || now >= nextBacklog)
            {
                nextBacklog = now + BacklogInterval;
                await RunSafeAsync("KI-Rückstand nachholen", commands.RequeueAiBacklogAsync, stoppingToken);
                await RunSafeAsync("Embeddings abgleichen", embeddings.SynchronizeAsync, stoppingToken);
                await RunSafeAsync("Textqualität prüfen", ReviewTextQualityAsync, stoppingToken);
            }
            if (now >= nextCleanup)
            {
                nextCleanup = now + CleanupInterval;
                await RunSafeAsync("Aufbewahrungsfristen", ApplyRetentionAsync, stoppingToken);
                await RunSafeAsync("Temporäre Dateien", ct => Task.FromResult(CleanupTemp(store.Options.Temp, now - TempMaxAge)), stoppingToken);
            }
        }
    }

    /// <returns><c>true</c> bei einem Weckruf (geänderte Einstellungen/Modelle), <c>false</c> beim regulären Takt, <c>null</c> beim Beenden.</returns>
    private async Task<bool?> NextAsync(CancellationToken ct)
    {
        try { return await signals.Backlog.WaitAsync(Tick, ct); }
        catch (OperationCanceledException) { return null; }
    }

    private async Task RunSafeAsync(string name, Func<CancellationToken, Task<int>> action, CancellationToken ct)
    {
        try
        {
            var count = await action(ct);
            if (count > 0) logger.LogDebug("Wartung „{Name}“: {Count} Einträge.", name, count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Wartung „{Name}“ fehlgeschlagen: {Message}", name, ex.Message);
        }
    }

    /// <summary>Prüft nach einer Pipeline-Änderung gespeicherte Textebenen in Schüben nach, bis keine veralteten Dokumente mehr übrig sind.</summary>
    private async Task<int> ReviewTextQualityAsync(CancellationToken ct)
    {
        var requeued = 0;
        for (var batch = 0; batch < 40; batch++)
        {
            var review = await commands.ReviewTextQualityAsync(ct);
            requeued += review.Requeued;
            if (review.Checked < 500) break;
        }
        return requeued;
    }

    private async Task<int> ApplyRetentionAsync(CancellationToken ct)
    {
        var retention = (await settingsService.GetAsync(ct)).Retention;
        var total = await queue.PurgeAsync(TimeSpan.FromDays(Math.Max(1, retention.FinishedJobsDays)), ct);
        total += await DeleteInBatchesAsync("processing_events", Math.Max(1, retention.ProcessingEventsDays), ct);
        total += await DeleteInBatchesAsync("audit_events", Math.Max(30, retention.AuditEventsDays), ct);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var command = new NpgsqlCommand("DELETE FROM worker_status WHERE heartbeat_at < now() - interval '1 day'", connection))
            total += await command.ExecuteNonQueryAsync(ct);
        if (total > 0) logger.LogInformation("Aufbewahrungsfristen angewendet: {Count} alte Einträge entfernt.", total);
        return total;
    }

    private async Task<int> DeleteInBatchesAsync(string table, int days, CancellationToken ct)
    {
        // Tabellenname stammt ausschließlich aus Konstanten dieser Klasse.
        var sql = $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE timestamp < now() - make_interval(days => @days) LIMIT 20000)";
        var total = 0;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        while (true)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("days", days);
            var deleted = await command.ExecuteNonQueryAsync(ct);
            total += deleted;
            if (deleted < 20000) return total;
        }
    }

    /// <summary>Löscht Dateien und leere Verzeichnisse im Temp-Bereich, die älter als <paramref name="olderThan"/> sind.</summary>
    internal static int CleanupTemp(string tempRoot, DateTimeOffset olderThan)
    {
        if (!Directory.Exists(tempRoot)) return 0;
        var removed = 0;
        foreach (var entry in new DirectoryInfo(tempRoot).EnumerateFileSystemInfos())
        {
            try
            {
                if (entry.LastWriteTimeUtc >= olderThan.UtcDateTime) continue;
                if (entry is DirectoryInfo directory)
                {
                    if (directory.EnumerateFiles("*", SearchOption.AllDirectories).Any(f => f.LastWriteTimeUtc >= olderThan.UtcDateTime)) continue;
                    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) directory.Delete();
                    else directory.Delete(recursive: true);
                }
                else entry.Delete();
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In Benutzung oder bereits entfernt – beim nächsten Durchlauf erneut versuchen.
            }
        }
        return removed;
    }
}
