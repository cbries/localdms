using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace Dms.Worker.Services;

/// <summary>
/// Überwacht Quellverzeichnisse per FileSystemWatcher (inotify) und plant nach kurzer Ruhephase einen Teil-Scan der geänderten Pfade.
/// Bei Pufferüberlauf oder fehlender Überwachung (Netzlaufwerke) greift der periodische Vollscan des <see cref="ScanScheduler"/>.
/// </summary>
public sealed class SourceWatcherService(
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    FileStore store,
    WorkerSignals signals,
    StartupGate gate,
    ILogger<SourceWatcherService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    /// <summary>Ruhezeit nach dem letzten Ereignis, bevor gescannt wird (Kopiervorgänge bündeln).</summary>
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);
    /// <summary>Spätestens nach dieser Zeit wird auch bei andauernden Änderungen gescannt.</summary>
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);
    internal const int MaxPathsPerJob = 2000;

    private readonly Dictionary<Guid, Watched> _watchers = [];
    private readonly Dictionary<Guid, PendingChanges> _pending = [];
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _failed = [];

    private sealed record Watched(Guid SourceId, string Name, string Root, bool Recursive, SourceKind Kind, FileSystemWatcher Watcher);

    internal sealed class PendingChanges(DateTime now)
    {
        public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);
        public bool FullScan { get; set; }
        public DateTime FirstEventUtc { get; } = now;
        public DateTime LastEventUtc { get; set; } = now;
        public bool IsDue(DateTime now) => now - LastEventUtc >= QuietPeriod || now - FirstEventUtc >= MaxDelay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Quellenüberwachung konnte nicht aktualisiert werden: {Message}", ex.Message);
                }

                var refreshAt = DateTime.UtcNow + RefreshInterval;
                while (DateTime.UtcNow < refreshAt && !stoppingToken.IsCancellationRequested)
                {
                    await FlushDueAsync(stoppingToken);
                    if (await signals.Sources.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken)) break;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_lock)
            {
                foreach (var watched in _watchers.Values) watched.Watcher.Dispose();
                _watchers.Clear();
            }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sources = await db.Sources.AsNoTracking()
            .Where(s => s.Enabled && s.WatchChanges && s.Kind != SourceKind.Managed)
            .Select(s => new { s.Id, s.Name, s.RootPath, s.Recursive, s.Kind })
            .ToListAsync(ct);

        var desired = new Dictionary<Guid, (string Name, string Root, bool Recursive, SourceKind Kind)>();
        foreach (var source in sources)
        {
            string root;
            try { root = PathGuard.NormalizeRoot(source.RootPath); }
            catch (ArgumentException) { continue; }
            if (!PathGuard.IsWithinAny(store.Options.EffectiveSourceRoots, root) || !Directory.Exists(root)) continue;
            desired[source.Id] = (source.Name, root, source.Recursive, source.Kind);
        }

        lock (_lock)
        {
            foreach (var (id, watched) in _watchers.ToList())
            {
                if (desired.TryGetValue(id, out var wanted) && wanted.Root == watched.Root && wanted.Recursive == watched.Recursive) continue;
                watched.Watcher.Dispose();
                _watchers.Remove(id);
                logger.LogInformation("Überwachung von {Source} beendet.", watched.Name);
            }
        }

        foreach (var (id, wanted) in desired)
        {
            lock (_lock)
            {
                if (_watchers.ContainsKey(id)) continue;
            }
            var watcher = new FileSystemWatcher(wanted.Root)
            {
                IncludeSubdirectories = wanted.Recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            var watched = new Watched(id, wanted.Name, wanted.Root, wanted.Recursive, wanted.Kind, watcher);
            watcher.Created += (_, e) => OnChanged(watched, e.FullPath);
            watcher.Changed += (_, e) => OnChanged(watched, e.FullPath);
            watcher.Deleted += (_, e) => OnChanged(watched, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                OnChanged(watched, e.OldFullPath);
                OnChanged(watched, e.FullPath);
            };
            watcher.Error += (_, e) => OnError(watched, e.GetException());
            try
            {
                watcher.EnableRaisingEvents = true;
                lock (_lock) _watchers[id] = watched;
                _failed.Remove(id);
                logger.LogInformation("Überwache {Source} ({Root}) auf Änderungen.", wanted.Name, wanted.Root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
            {
                watcher.Dispose();
                if (_failed.Add(id))
                    logger.LogWarning("Änderungsüberwachung für {Source} nicht möglich ({Message}). Es wird nur periodisch gescannt.", wanted.Name, ex.Message);
            }
        }
    }

    private void OnChanged(Watched watched, string fullPath)
    {
        var relative = ToRelative(watched.Root, fullPath);
        if (relative is null) return;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_pending.TryGetValue(watched.SourceId, out var pending))
            {
                pending = new PendingChanges(now);
                _pending[watched.SourceId] = pending;
            }
            pending.LastEventUtc = now;
            if (pending.FullScan) return;
            pending.Paths.Add(relative);
            if (pending.Paths.Count > MaxPathsPerJob)
            {
                pending.FullScan = true;
                pending.Paths.Clear();
            }
        }
    }

    private void OnError(Watched watched, Exception exception)
    {
        logger.LogWarning("Änderungsüberwachung von {Source} meldet: {Message} – es wird ein vollständiger Scan geplant.", watched.Name, exception.Message);
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_pending.TryGetValue(watched.SourceId, out var pending))
            {
                pending = new PendingChanges(now);
                _pending[watched.SourceId] = pending;
            }
            pending.FullScan = true;
            pending.Paths.Clear();
        }
    }

    /// <summary>Relativer, normalisierter Pfad oder <c>null</c> für irrelevante Ereignisse (temporäre/versteckte Dateien, außerhalb der Wurzel).</summary>
    internal static string? ToRelative(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (relative is "." or "" || relative.StartsWith("../", StringComparison.Ordinal) || relative == ".." || Path.IsPathRooted(relative)) return null;
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return null;
        if (segments[..^1].Any(PathGuard.IsIgnoredDirectoryName)) return null;
        var last = segments[^1];
        if (PathGuard.IsIgnoredFileName(last) || PathGuard.IsIgnoredDirectoryName(last)) return null;
        return relative;
    }

    private async Task FlushDueAsync(CancellationToken ct)
    {
        List<(Guid SourceId, SourceKind Kind, PendingChanges Changes)> due = [];
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            foreach (var (id, pending) in _pending.ToList())
            {
                if (!pending.IsDue(now)) continue;
                _pending.Remove(id);
                var kind = _watchers.TryGetValue(id, out var watched) ? watched.Kind : SourceKind.Reference;
                due.Add((id, kind, pending));
            }
        }

        foreach (var (sourceId, kind, changes) in due)
        {
            var priority = kind == SourceKind.Inbox ? JobPriority.Inbox : JobPriority.NewFile;
            try
            {
                if (changes.FullScan)
                {
                    await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: sourceId, Priority: priority,
                        Payload: new JobPayload { FullScan = true }), ct);
                }
                else if (changes.Paths.Count > 0)
                {
                    // Eigener Dedup-Schlüssel je Änderungspaket: ein bereits laufender Scan darf neue Pfade nicht verschlucken.
                    await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: sourceId, Priority: priority,
                        Payload: new JobPayload { FullScan = false, Paths = changes.Paths.Order(StringComparer.Ordinal).ToList() },
                        DedupKey: $"watch:{sourceId}:{Guid.NewGuid():N}"), ct);
                    logger.LogDebug("{Count} geänderte Pfad(e) in Quelle {SourceId} zum Scan eingeplant.", changes.Paths.Count, sourceId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Scan nach Dateiänderung konnte nicht eingeplant werden: {Message}", ex.Message);
            }
        }
    }
}
