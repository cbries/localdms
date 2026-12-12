using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dms.Infrastructure.Processing;

public sealed record SourceInput(
    string Name,
    SourceKind Kind,
    string RootPath,
    bool Enabled,
    bool Recursive,
    bool WatchChanges,
    int ScanIntervalMinutes,
    bool KeepManagedCopy,
    InboxAfterImport AfterImport,
    string? IncludePatterns,
    string? ExcludePatterns);

public sealed record SourceResult(bool Success, string? Error, Guid? Id = null, long? ScanJobId = null)
{
    public static SourceResult Fail(string error) => new(false, error);
}

public sealed record SourceRemoval(int TrashedDocuments, int KeptDocuments);

/// <summary>
/// Anlegen, Ändern und Entfernen von Dokumentenquellen inkl. Pfadprüfung (nur freigegebene Wurzeln, keine Überschneidungen,
/// keine Systemordner). Originaldateien werden dabei niemals verändert.
/// </summary>
public sealed class SourceManager(
    IDbContextFactory<DmsDbContext> dbFactory,
    IOptions<StorageOptions> storage,
    JobQueue queue,
    DocumentCommands commands,
    Notifier notifier,
    ILogger<SourceManager> logger)
{
    public IReadOnlyList<string> AllowedRoots => storage.Value.EffectiveSourceRoots.Select(PathGuard.NormalizeRoot).Distinct().ToList();

    /// <summary>Prüft einen Quellpfad und liefert den normalisierten Pfad oder eine verständliche Fehlermeldung.</summary>
    public async Task<(string? Path, string? Error)> ValidatePathAsync(string? rootPath, Guid? ignoreSourceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return (null, "Bitte einen Ordner auswählen.");
        string full;
        try
        {
            full = PathGuard.NormalizeRoot(rootPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, "Der Pfad ist ungültig.");
        }
        if (!PathGuard.IsWithinAny(AllowedRoots, full))
            return (null, $"Der Ordner liegt außerhalb der freigegebenen Verzeichnisse ({string.Join(", ", AllowedRoots)}). Weitere Ordner werden als Docker-Volume eingebunden – siehe Dokumentation.");
        if (storage.Value.ManagedRoots.Any(r => PathGuard.IsWithin(r, full) || PathGuard.IsWithin(full, r)))
            return (null, "Interne Datenverzeichnisse des DMS können nicht als Quelle verwendet werden.");
        if (!Directory.Exists(full)) return (null, "Der Ordner existiert nicht oder ist nicht eingebunden.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var others = await db.Sources.AsNoTracking()
            .Where(s => s.Kind != SourceKind.Managed && (ignoreSourceId == null || s.Id != ignoreSourceId))
            .Select(s => new { s.Name, s.RootPath }).ToListAsync(ct);
        foreach (var other in others)
        {
            if (PathGuard.IsWithin(other.RootPath, full) || PathGuard.IsWithin(full, other.RootPath))
                return (null, $"Der Ordner überschneidet sich mit der Quelle „{other.Name}“ ({other.RootPath}). Überlappende Quellen würden Dateien doppelt erfassen.");
        }
        return (full, null);
    }

    public async Task<SourceResult> CreateAsync(SourceInput input, CancellationToken ct)
    {
        var error = ValidateInput(input, isSystem: false);
        if (error is not null) return SourceResult.Fail(error);
        var (path, pathError) = await ValidatePathAsync(input.RootPath, null, ct);
        if (path is null) return SourceResult.Fail(pathError!);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var name = input.Name.Trim();
        if (await db.Sources.AnyAsync(s => s.Name == name, ct)) return SourceResult.Fail($"Eine Quelle mit dem Namen „{name}“ existiert bereits.");
        var source = new DocumentSource();
        Apply(source, input, path);
        db.Sources.Add(source);
        await db.SaveChangesAsync(ct);

        long? jobId = null;
        if (source.Enabled)
            jobId = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source.Id, Priority: JobPriority.Manual, Payload: new JobPayload { FullScan = true }), ct);
        await notifier.NotifyAsync(Channels.Settings, "sources", ct);
        logger.LogInformation("Quelle {Name} ({Path}) angelegt.", source.Name, source.RootPath);
        return new SourceResult(true, null, source.Id, jobId);
    }

    public async Task<SourceResult> UpdateAsync(Guid id, SourceInput input, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return SourceResult.Fail("Die Quelle wurde nicht gefunden.");
        if (source.Kind == SourceKind.Managed) return SourceResult.Fail("Der Upload-Speicher wird automatisch verwaltet.");

        var error = ValidateInput(input, source.IsSystem);
        if (error is not null) return SourceResult.Fail(error);
        var name = input.Name.Trim();
        if (await db.Sources.AnyAsync(s => s.Name == name && s.Id != id, ct)) return SourceResult.Fail($"Eine Quelle mit dem Namen „{name}“ existiert bereits.");

        var path = source.RootPath;
        if (!source.IsSystem && !string.Equals(PathGuard.NormalizeRoot(input.RootPath), PathGuard.NormalizeRoot(source.RootPath), StringComparison.Ordinal))
        {
            var (validated, pathError) = await ValidatePathAsync(input.RootPath, id, ct);
            if (validated is null) return SourceResult.Fail(pathError!);
            path = validated;
        }
        var wasEnabled = source.Enabled;
        var pathChanged = !string.Equals(path, source.RootPath, StringComparison.Ordinal);
        // System-Quellen behalten Art und Pfad (Eingangsordner aus der Konfiguration).
        Apply(source, source.IsSystem ? input with { Kind = source.Kind } : input, path);
        await db.SaveChangesAsync(ct);

        long? jobId = null;
        if (source.Enabled && (!wasEnabled || pathChanged))
            jobId = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: source.Id, Priority: JobPriority.Manual, Payload: new JobPayload { FullScan = true }), ct);
        await notifier.NotifyAsync(Channels.Settings, "sources", ct);
        return new SourceResult(true, null, source.Id, jobId);
    }

    /// <summary>Stellt einen manuellen Scan ein. <paramref name="full"/> prüft zusätzlich alle bekannten Dateien auf Änderungen.</summary>
    public async Task<SourceResult> ScanAsync(Guid id, bool full, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return SourceResult.Fail("Die Quelle wurde nicht gefunden.");
        if (source.Kind == SourceKind.Managed) return SourceResult.Fail("Der Upload-Speicher wird nicht gescannt.");
        if (!source.Enabled) return SourceResult.Fail("Die Quelle ist deaktiviert – bitte zuerst aktivieren.");
        var jobId = await queue.EnqueueAsync(new EnqueueRequest(JobType.ScanSource, SourceId: id, Priority: JobPriority.Manual,
            Payload: new JobPayload { FullScan = full }), ct);
        return new SourceResult(true, null, id, jobId);
    }

    /// <summary>Anzahl der Dokumente, die ausschließlich in dieser Quelle liegen (für die Rückfrage vor dem Entfernen).</summary>
    public async Task<(int Exclusive, int Shared)> CountDocumentsAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await ExclusiveDocumentIdsAsync(db, id, ct);
        var total = await db.Locations.Where(l => l.SourceId == id).Select(l => l.DocumentId).Distinct().CountAsync(ct);
        return (ids.Count, total - ids.Count);
    }

    /// <summary>
    /// Entfernt eine Quelle aus dem DMS. Dokumente, die nur hier liegen und keine verwaltete Kopie besitzen, wandern in den Papierkorb
    /// (wiederherstellbar; wird die Quelle erneut angelegt, werden die Dateien wieder zugeordnet). Dateien bleiben unangetastet.
    /// </summary>
    public async Task<SourceRemoval?> RemoveAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null || source.IsSystem) return null;

        var exclusive = await ExclusiveDocumentIdsAsync(db, id, ct);
        var all = await db.Locations.Where(l => l.SourceId == id).Select(l => l.DocumentId).Distinct().CountAsync(ct);
        await db.Jobs.Where(j => j.SourceId == id && j.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.FinishedAt, DateTimeOffset.UtcNow)
                .SetProperty(j => j.LastError, "Quelle entfernt"), ct);
        var trashed = 0;
        foreach (var batch in exclusive.Chunk(500)) trashed += await commands.MoveToTrashAsync(batch, ct);
        db.Sources.Remove(source);
        await db.SaveChangesAsync(ct);
        await notifier.NotifyAsync(Channels.Settings, "sources", ct);
        logger.LogInformation("Quelle {Name} entfernt: {Trashed} Dokument(e) in den Papierkorb verschoben, {Kept} weiterhin über andere Speicherorte verfügbar.",
            source.Name, trashed, all - exclusive.Count);
        return new SourceRemoval(trashed, all - exclusive.Count);
    }

    private static async Task<List<Guid>> ExclusiveDocumentIdsAsync(DmsDbContext db, Guid sourceId, CancellationToken ct) =>
        await db.Documents
            .Where(d => d.Locations.Any(l => l.SourceId == sourceId) && !d.Locations.Any(l => l.SourceId != sourceId) && d.StoragePath == null)
            .Select(d => d.Id).ToListAsync(ct);

    private static string? ValidateInput(SourceInput input, bool isSystem)
    {
        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200) return "Bitte einen Namen (max. 200 Zeichen) angeben.";
        if (!isSystem && input.Kind is not (SourceKind.Reference or SourceKind.Inbox)) return "Ungültige Quellart.";
        if (input.ScanIntervalMinutes is < 0 or > 10080) return "Das Scan-Intervall muss zwischen 0 (nur Überwachung/manuell) und 10080 Minuten liegen.";
        if ((input.IncludePatterns?.Length ?? 0) > 2000 || (input.ExcludePatterns?.Length ?? 0) > 2000) return "Die Dateimuster sind zu lang.";
        return null;
    }

    private static void Apply(DocumentSource source, SourceInput input, string path)
    {
        source.Name = input.Name.Trim();
        source.Kind = input.Kind;
        source.RootPath = path;
        source.Enabled = input.Enabled;
        source.Recursive = input.Recursive;
        source.WatchChanges = input.WatchChanges;
        source.ScanIntervalMinutes = input.ScanIntervalMinutes;
        source.KeepManagedCopy = input.Kind == SourceKind.Reference && input.KeepManagedCopy;
        source.AfterImport = input.Kind == SourceKind.Inbox ? input.AfterImport : InboxAfterImport.Keep;
        source.IncludePatterns = string.IsNullOrWhiteSpace(input.IncludePatterns) ? null : input.IncludePatterns.Trim();
        source.ExcludePatterns = string.IsNullOrWhiteSpace(input.ExcludePatterns) ? null : input.ExcludePatterns.Trim();
    }
}
