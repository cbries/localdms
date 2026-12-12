using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dms.Worker.Services;

/// <summary>
/// Plant vollständige Scans: beim Start für alle Quellen (Änderungen während der Ausfallzeit), danach gemäß Scanintervall.
/// Nie erfolgreich gescannte oder nicht erreichbare Quellen werden alle <see cref="RetryInterval"/> erneut versucht.
/// </summary>
public sealed class ScanScheduler(
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    StartupGate gate,
    TimeProvider time,
    ILogger<ScanScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    private readonly Dictionary<Guid, DateTimeOffset> _lastPlanned = [];

    internal sealed record SourceState(Guid Id, SourceKind Kind, SourceStatus Status, int IntervalMinutes, DateTimeOffset? LastCompleted);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var startup = true;
        using var timer = new PeriodicTimer(TickInterval, time);
        do
        {
            try
            {
                await PlanAsync(startup, stoppingToken);
                startup = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Scans konnten nicht geplant werden: {Message}", ex.Message);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task PlanAsync(bool startup, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sources = await db.Sources.AsNoTracking()
            .Where(s => s.Enabled && s.Kind != SourceKind.Managed)
            .Select(s => new SourceState(s.Id, s.Kind, s.Status, s.ScanIntervalMinutes, s.LastScanCompletedAt))
            .ToListAsync(ct);
        var now = time.GetUtcNow();
        var requests = new List<EnqueueRequest>();
        foreach (var source in sources)
        {
            _lastPlanned.TryGetValue(source.Id, out var lastPlanned);
            if (!startup && !IsDue(source, lastPlanned == default ? null : lastPlanned, now)) continue;
            _lastPlanned[source.Id] = now;
            requests.Add(new EnqueueRequest(JobType.ScanSource, SourceId: source.Id,
                Priority: source.Kind == SourceKind.Inbox ? JobPriority.Inbox : JobPriority.NewFile,
                Payload: new JobPayload { FullScan = true }));
        }
        if (requests.Count == 0) return;
        var planned = await queue.EnqueueManyAsync(requests, ct);
        if (startup) logger.LogInformation("Startscan für {Count} Quelle(n) eingeplant.", planned);
        else logger.LogDebug("{Count} periodische(r) Scan(s) eingeplant.", planned);
    }

    /// <summary>Fälligkeit eines Vollscans (ohne Startscan).</summary>
    internal static bool IsDue(SourceState source, DateTimeOffset? lastPlanned, DateTimeOffset now)
    {
        var sinceLastPlanned = lastPlanned is null ? TimeSpan.MaxValue : now - lastPlanned.Value;
        // Noch nie abgeschlossen (Erstimport fehlgeschlagen, Laufwerk fehlte) oder aktuell offline: regelmäßig erneut versuchen.
        if (source.LastCompleted is null || source.Status == SourceStatus.Offline) return sinceLastPlanned >= RetryInterval;
        if (source.IntervalMinutes <= 0) return false;
        var interval = TimeSpan.FromMinutes(source.IntervalMinutes);
        return now - source.LastCompleted.Value >= interval && sinceLastPlanned >= interval;
    }
}
