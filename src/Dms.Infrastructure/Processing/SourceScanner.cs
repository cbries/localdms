using System.IO.Enumeration;
using System.Text.Json;
using Dms.Core.Domain;
using Dms.Core.Jobs;
using Dms.Core.Scanning;
using Dms.Core.Security;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Processing;

public sealed class ScanReport
{
    public int Files { get; set; }
    public int New { get; set; }
    public int Changed { get; set; }
    public int Unchanged { get; set; }
    public int Reappeared { get; set; }
    public int Missing { get; set; }
    public int Unsupported { get; set; }
    public int Excluded { get; set; }
    public int TooLarge { get; set; }
    public int Empty { get; set; }
    public int Errors { get; set; }
    public bool Completed { get; set; }
    public string? Warning { get; set; }
    public long DurationMs { get; set; }
    /// <summary>Nicht unterstützte Endungen mit Anzahl und Beispielen.</summary>
    public Dictionary<string, UnsupportedExtension> UnsupportedExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ScanIssue> Issues { get; } = [];

    public void AddUnsupported(string relativePath)
    {
        var extension = Path.GetExtension(relativePath);
        if (string.IsNullOrEmpty(extension)) extension = "(ohne Endung)";
        if (!UnsupportedExtensions.TryGetValue(extension, out var entry))
        {
            if (UnsupportedExtensions.Count >= 100) return;
            UnsupportedExtensions[extension] = entry = new UnsupportedExtension();
        }
        entry.Count++;
        if (entry.Examples.Count < 3) entry.Examples.Add(relativePath);
    }

    public void AddIssue(string path, string message)
    {
        if (Issues.Count < 200) Issues.Add(new ScanIssue(path, message));
    }
}

public sealed class UnsupportedExtension
{
    public int Count { get; set; }
    public List<string> Examples { get; } = [];
}

public sealed record ScanIssue(string Path, string Message);

/// <summary>
/// Durchsucht eine Quelle nach neuen, geänderten und verschwundenen Dateien. Der Scan selbst liest keine Dateiinhalte:
/// er vergleicht Größe und Änderungszeit und plant für Neues Import-Jobs ein. Fehlende Dateien werden nur nach einem
/// vollständigen, erfolgreichen Scan und unterhalb einer Sicherheitsschwelle als „fehlt“ markiert.
/// </summary>
public sealed class SourceScanner(
    IDbContextFactory<DmsDbContext> dbFactory,
    NpgsqlDataSource dataSource,
    JobQueue queue,
    FileStore store,
    SettingsService settingsService,
    Notifier notifier,
    ILogger<SourceScanner> logger)
{
    private const int BatchSize = 500;

    private sealed record KnownLocation(Guid Id, Guid DocumentId, long SizeBytes, DateTimeOffset? FileModifiedAt, LocationStatus Status);

    public async Task<ScanReport> ScanAsync(Guid sourceId, bool fullScan, IReadOnlyCollection<string>? changedPaths,
        Func<string, int?, Task> progress, CancellationToken ct)
    {
        var report = new ScanReport();
        var started = DateTimeOffset.UtcNow;
        var settings = await settingsService.GetAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == sourceId, ct)
                     ?? throw new PermanentJobException("Die Quelle existiert nicht mehr.");
        if (source.Kind == SourceKind.Managed)
        {
            report.Completed = true;
            return report;
        }
        if (!source.Enabled)
        {
            report.Warning = "Die Quelle ist deaktiviert.";
            return report;
        }

        var root = PathGuard.NormalizeRoot(source.RootPath);
        if (!PathGuard.IsWithinAny(store.Options.EffectiveSourceRoots, root))
        {
            await SetStatusAsync(db, source, SourceStatus.Error,
                $"Der Pfad liegt außerhalb der freigegebenen Quellverzeichnisse ({string.Join(", ", store.Options.EffectiveSourceRoots)}).", ct);
            throw new PermanentJobException("Quellpfad nicht freigegeben.");
        }
        if (!Directory.Exists(root))
        {
            // Nicht erreichbar (z. B. NAS nicht eingehängt): nichts als fehlend markieren, später erneut versuchen.
            await SetStatusAsync(db, source, SourceStatus.Offline, "Das Verzeichnis ist nicht erreichbar. Dokumente bleiben erhalten und werden nicht als fehlend markiert.", ct);
            logger.LogWarning("Quelle {Source} ist offline: {Root} nicht erreichbar.", source.Name, root);
            report.Warning = "offline";
            return report;
        }

        source.LastScanStartedAt = started;
        source.Status = source.Status == SourceStatus.Unknown ? SourceStatus.Online : source.Status;
        await db.SaveChangesAsync(ct);

        var known = await db.Locations.AsNoTracking().Where(l => l.SourceId == sourceId)
            .Select(l => new { l.RelativePath, Value = new KnownLocation(l.Id, l.DocumentId, l.SizeBytes, l.FileModifiedAt, l.Status) })
            .ToDictionaryAsync(x => x.RelativePath, x => x.Value, StringComparer.Ordinal, ct);
        var neverScanned = source.LastScanCompletedAt is null;
        var priority = source.Kind == SourceKind.Inbox ? JobPriority.Inbox : neverScanned ? JobPriority.InitialImport : JobPriority.NewFile;
        var matcher = BuildMatcher(source);
        var maxBytes = (long)Math.Max(1, settings.Processing.MaxFileSizeMb) * 1024 * 1024;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var touched = new List<Guid>();
        var reappeared = new List<Guid>();
        var pending = new List<EnqueueRequest>();
        var partial = changedPaths is { Count: > 0 } && !fullScan;

        async Task FlushAsync()
        {
            if (pending.Count > 0)
            {
                await queue.EnqueueManyAsync(pending, ct);
                pending.Clear();
            }
            if (touched.Count > 0)
            {
                await ExecuteAsync("UPDATE document_locations SET last_seen_at = now() WHERE id = ANY(@ids)", touched, ct);
                touched.Clear();
            }
            if (reappeared.Count > 0)
            {
                await ExecuteAsync("UPDATE document_locations SET status = 0, missing_since = NULL, last_seen_at = now() WHERE id = ANY(@ids)", reappeared, ct);
                reappeared.Clear();
            }
        }

        try
        {
            foreach (var file in partial ? EnumeratePaths(root, changedPaths!, source.Recursive) : EnumerateFiles(root, source.Recursive))
            {
                ct.ThrowIfCancellationRequested();
                report.Files++;
                var relative = file.RelativePath;
                seen.Add(relative);
                if (report.Files % 1000 == 0) await progress($"{report.Files:N0} Dateien geprüft, {report.New:N0} neu", null);

                if (matcher is not null && !matcher.Match(relative).HasMatches)
                {
                    report.Excluded++;
                    continue;
                }
                if (!FileFormats.IsSupported(relative))
                {
                    report.Unsupported++;
                    report.AddUnsupported(relative);
                    continue;
                }
                if (file.Length == 0)
                {
                    report.Empty++;
                    report.AddIssue(relative, "Leere Datei (0 Byte) – wird übersprungen.");
                    continue;
                }
                if (file.Length > maxBytes)
                {
                    report.TooLarge++;
                    report.AddIssue(relative, $"Datei ist größer als das Limit von {settings.Processing.MaxFileSizeMb} MB.");
                    continue;
                }

                if (known.TryGetValue(relative, out var location))
                {
                    var unchanged = location.SizeBytes == file.Length && location.FileModifiedAt is { } modified
                                    && Math.Abs((modified - file.Modified).TotalSeconds) < 2;
                    if (unchanged)
                    {
                        report.Unchanged++;
                        if (location.Status == LocationStatus.Missing)
                        {
                            report.Reappeared++;
                            reappeared.Add(location.Id);
                        }
                        else touched.Add(location.Id);
                        if (touched.Count + reappeared.Count >= BatchSize) await FlushAsync();
                        continue;
                    }
                    report.Changed++;
                }
                else report.New++;

                pending.Add(new EnqueueRequest(JobType.Import, SourceId: sourceId, Priority: priority,
                    Payload: new JobPayload { Path = relative }, DedupKey: JobRules.DedupKey(JobType.Import, null, sourceId, relative)));
                if (pending.Count >= BatchSize) await FlushAsync();
            }
            await FlushAsync();
            report.Completed = true;
        }
        catch (OperationCanceledException)
        {
            await FlushAsync();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors++;
            report.AddIssue(root, ex.Message);
            logger.LogWarning(ex, "Scan der Quelle {Source} wurde abgebrochen.", source.Name);
            await FlushAsync();
        }

        // Fehlende Dateien: nur nach vollständigem Scan und mit Schutz vor Massenmarkierung (z. B. leerer Mountpoint).
        if (partial)
        {
            var gone = FindGone(root, changedPaths!, seen, known.ToDictionary(k => k.Key, k => (k.Value.Id, k.Value.Status == LocationStatus.Present), StringComparer.Ordinal));
            if (gone.Count > 0)
            {
                // Vom Dateiwächter gemeldete Löschungen (Datei oder ganzer Ordner): Nicht-Existenz wurde direkt geprüft.
                await ExecuteAsync("UPDATE document_locations SET status = 1, missing_since = now() WHERE id = ANY(@ids)", gone, ct);
                report.Missing += gone.Count;
            }
        }
        else if (report.Completed)
        {
            var presentKnown = known.Where(k => k.Value.Status == LocationStatus.Present).ToList();
            var missing = presentKnown.Where(k => !seen.Contains(k.Key)).Select(k => k.Value.Id).ToList();
            var decision = MissingFilePolicy.Decide(presentKnown.Count, missing.Count, scanCompleted: true);
            if (missing.Count > 0 && decision.MarkMissing)
            {
                foreach (var batch in missing.Chunk(5000))
                    await ExecuteAsync("UPDATE document_locations SET status = 1, missing_since = now() WHERE id = ANY(@ids)", batch, ct);
                report.Missing = missing.Count;
            }
            else if (missing.Count > 0)
            {
                report.Warning = decision.Warning;
                logger.LogWarning("Quelle {Source}: {Warning}", source.Name, decision.Warning);
            }
        }

        report.DurationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
        await db.Entry(source).ReloadAsync(ct);
        if (!partial)
        {
            source.LastScanCompletedAt = report.Completed ? DateTimeOffset.UtcNow : source.LastScanCompletedAt;
            source.LastScanFileCount = report.Files;
            source.LastScanNewCount = report.New + report.Changed;
            source.LastScanUnsupportedCount = report.Unsupported;
            source.LastScanErrorCount = report.Errors + report.TooLarge + report.Empty;
            source.LastScanReport = JsonSerializer.Serialize(report, JsonSerializerOptions.Web);
        }
        source.Status = !report.Completed ? SourceStatus.Error : report.Warning is not null ? SourceStatus.Warning : SourceStatus.Online;
        source.StatusMessage = !report.Completed ? report.Issues.LastOrDefault()?.Message : report.Warning;
        await db.SaveChangesAsync(ct);
        await notifier.NotifyAsync(Channels.Documents, JsonSerializer.Serialize(new { kind = "source-scanned", id = sourceId }), ct);

        logger.LogInformation(
            "Scan {Source}: {Files} Dateien, {New} neu, {Changed} geändert, {Missing} fehlen, {Unsupported} nicht unterstützt ({Duration} ms).",
            source.Name, report.Files, report.New, report.Changed, report.Missing, report.Unsupported, report.DurationMs);
        return report;
    }

    private async Task SetStatusAsync(DmsDbContext db, DocumentSource source, SourceStatus status, string message, CancellationToken ct)
    {
        source.Status = status;
        source.StatusMessage = message;
        await db.SaveChangesAsync(ct);
        await notifier.NotifyAsync(Channels.Documents, JsonSerializer.Serialize(new { kind = "source-status", id = source.Id }), ct);
    }

    private async Task ExecuteAsync(string sql, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static Matcher? BuildMatcher(DocumentSource source)
    {
        var includes = SplitPatterns(source.IncludePatterns);
        var excludes = SplitPatterns(source.ExcludePatterns);
        if (includes.Count == 0 && excludes.Count == 0) return null;
        var matcher = new Matcher(OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (includes.Count == 0) matcher.AddInclude("**/*");
        foreach (var include in includes) matcher.AddInclude(include);
        foreach (var exclude in excludes) matcher.AddExclude(exclude);
        return matcher;
    }

    internal static List<string> SplitPatterns(string? patterns) =>
        string.IsNullOrWhiteSpace(patterns)
            ? []
            : patterns.Split(['\n', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Contains('/') || p.StartsWith("**", StringComparison.Ordinal) ? p : "**/" + p).ToList();

    internal readonly record struct ScannedFile(string RelativePath, long Length, DateTimeOffset Modified);

    internal static IEnumerable<ScannedFile> EnumerateFiles(string root, bool recursive)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            // Symlinks werden nie verfolgt (Schutz vor Ausbrüchen aus den freigegebenen Verzeichnissen und vor Endlosschleifen).
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };
        var rootLength = root.Length + 1;
        return new FileSystemEnumerable<ScannedFile>(root,
            (ref FileSystemEntry entry) => new ScannedFile(
                entry.ToFullPath()[rootLength..].Replace('\\', '/'), entry.Length, entry.LastWriteTimeUtc), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !PathGuard.IsIgnoredFileName(entry.FileName.ToString()),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !PathGuard.IsIgnoredDirectoryName(entry.FileName.ToString()),
        };
    }

    /// <summary>Teil-Scan (Dateiwächter): einzelne Pfade prüfen; neu hinzugekommene Ordner werden vollständig aufgezählt.</summary>
    internal static IEnumerable<ScannedFile> EnumeratePaths(string root, IEnumerable<string> paths, bool recursive)
    {
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            var relative = NormalizeRelative(path);
            if (relative is null) continue;
            var segments = relative.Split('/');
            if (!recursive && segments.Length > 1) continue;
            if (segments[..^1].Any(PathGuard.IsIgnoredDirectoryName)) continue;
            var entry = Probe(root, relative);
            if (entry is { IsDirectory: false } file)
            {
                if (emitted.Add(relative)) yield return new ScannedFile(relative, file.Length, file.Modified);
            }
            else if (entry is { IsDirectory: true } && recursive && !PathGuard.IsIgnoredDirectoryName(segments[^1]))
            {
                foreach (var nested in EnumerateFiles(Path.Combine(root, relative), recursive: true))
                {
                    var nestedRelative = relative + "/" + nested.RelativePath;
                    if (emitted.Add(nestedRelative)) yield return nested with { RelativePath = nestedRelative };
                }
            }
        }
    }

    private readonly record struct ProbedEntry(bool IsDirectory, long Length, DateTimeOffset Modified);

    private static ProbedEntry? Probe(string root, string relative)
    {
        try
        {
            var full = PathGuard.ResolveExisting(root, relative);
            var info = new FileInfo(full);
            if (info.Exists) return PathGuard.IsIgnoredFileName(info.Name) ? null : new ProbedEntry(false, info.Length, info.LastWriteTimeUtc);
            return Directory.Exists(full) ? new ProbedEntry(true, 0, default) : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Bestandsorte, die zu einem gelöschten Pfad gehören (die Datei selbst oder alle Dateien eines gelöschten Ordners).</summary>
    internal static List<Guid> FindGone(string root, IEnumerable<string> changedPaths, IReadOnlySet<string> seen,
        IReadOnlyDictionary<string, (Guid Id, bool Present)> known)
    {
        var gone = new HashSet<Guid>();
        foreach (var path in changedPaths)
        {
            var relative = NormalizeRelative(path);
            if (relative is null || seen.Contains(relative)) continue;
            var full = Path.Combine(root, relative);
            if (File.Exists(full) || Directory.Exists(full)) continue;
            if (known.TryGetValue(relative, out var location))
            {
                if (location.Present) gone.Add(location.Id);
                continue;
            }
            var prefix = relative + "/";
            foreach (var (key, value) in known)
                if (value.Present && key.StartsWith(prefix, StringComparison.Ordinal)) gone.Add(value.Id);
        }
        return gone.ToList();
    }

    private static string? NormalizeRelative(string path)
    {
        var relative = path.Replace('\\', '/').Trim().TrimStart('/');
        return relative.Length == 0 || relative.Split('/').Any(s => s is ".." or ".") ? null : relative;
    }
}
