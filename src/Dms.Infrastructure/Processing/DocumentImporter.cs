using System.Text.Json;
using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Processing;

public enum ImportOutcomeKind { Imported, Unchanged, NewVersion, Duplicate, Moved, Restored, Skipped, Rejected }

public sealed record ImportOutcome(ImportOutcomeKind Kind, Guid? DocumentId, string Message);

/// <summary>
/// Übernimmt Dateien aus Quellen und Uploads. Identität eines Dokuments ist der SHA-256-Hash seines Inhalts:
/// identische Dateien an mehreren Orten ergeben ein Dokument mit mehreren Speicherorten.
/// </summary>
public sealed class DocumentImporter(
    IDbContextFactory<DmsDbContext> dbFactory,
    FileStore store,
    JobQueue queue,
    DocumentIndexer indexer,
    DocumentFiles documentFiles,
    SettingsService settingsService,
    Notifier notifier,
    ILogger<DocumentImporter> logger)
{
    public const string UploadSourceName = "Uploads";

    /// <summary>Import einer Datei aus einer Quelle (Scan oder Dateiwächter).</summary>
    public async Task<ImportOutcome> ImportFromSourceAsync(Guid sourceId, string relativePath, int priority, CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Quelle existiert nicht mehr.");
        if (!source.Enabled) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Quelle ist deaktiviert.");
        if (source.Kind == SourceKind.Managed) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Verwaltete Quellen werden nicht importiert.");
        if (!PathGuard.IsWithinAny(store.Options.EffectiveSourceRoots, source.RootPath))
            throw new PermanentJobException("Der Quellpfad liegt außerhalb der freigegebenen Verzeichnisse.");

        string fullPath;
        try
        {
            fullPath = PathGuard.ResolveExisting(source.RootPath, relativePath);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PermanentJobException(ex.Message, ex);
        }
        var info = new FileInfo(fullPath);
        if (!info.Exists) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Die Datei ist nicht mehr vorhanden.");
        var format = FileFormats.FromFileName(info.Name);
        if (format is null) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Dateiformat wird nicht unterstützt.");
        if (info.Length == 0) return new ImportOutcome(ImportOutcomeKind.Skipped, null, "Leere Datei.");

        // Dateien, die gerade noch geschrieben werden (Scanner, Kopiervorgang), erst nach einer Ruhephase übernehmen.
        var stability = TimeSpan.FromSeconds(Math.Max(0, settings.Processing.FileStabilitySeconds));
        var age = DateTimeOffset.UtcNow - info.LastWriteTimeUtc;
        if (age < stability) throw new DeferJobException(stability - age + TimeSpan.FromSeconds(1), "Datei wird noch geschrieben – Import wird verschoben.");

        var maxBytes = (long)Math.Max(1, settings.Processing.MaxFileSizeMb) * 1024 * 1024;
        if (info.Length > maxBytes)
        {
            logger.LogWarning("{Path} ist größer als {Limit} MB und wird nicht importiert.", relativePath, settings.Processing.MaxFileSizeMb);
            QuarantineIfInbox(source, fullPath, relativePath, "zu groß");
            return new ImportOutcome(ImportOutcomeKind.Rejected, null, $"Datei ist größer als {settings.Processing.MaxFileSizeMb} MB.");
        }

        var (sha256, size) = await FileStore.HashFileAsync(fullPath, ct);
        info.Refresh();
        if (info.Length != size || DateTimeOffset.UtcNow - info.LastWriteTimeUtc < stability)
            throw new DeferJobException(stability + TimeSpan.FromSeconds(2), "Datei hat sich während des Imports verändert.");
        var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);

        var location = await db.Locations.Include(l => l.Document)
            .FirstOrDefaultAsync(l => l.SourceId == sourceId && l.RelativePath == relativePath, ct);
        var existing = await db.Documents.FirstOrDefaultAsync(d => d.Sha256 == sha256, ct);

        ImportOutcome outcome;
        if (location?.Document is { } current && current.Sha256 == sha256)
        {
            Touch(location, size, modified);
            await db.SaveChangesAsync(ct);
            outcome = new ImportOutcome(ImportOutcomeKind.Unchanged, current.Id, "Unverändert.");
        }
        else if (location is not null)
        {
            outcome = await HandleChangedContentAsync(db, source, location, existing, fullPath, relativePath, sha256, size, modified, format, priority, settings, ct);
        }
        else if (existing is not null)
        {
            outcome = await HandleKnownContentAsync(db, source, existing, relativePath, size, modified, ct);
        }
        else
        {
            outcome = await CreateDocumentAsync(db, source, fullPath, relativePath, info.Name, sha256, size, modified, format, priority, settings, ct);
        }

        if (source.Kind == SourceKind.Inbox && source.AfterImport == InboxAfterImport.MoveToProcessed
            && outcome.Kind is ImportOutcomeKind.Imported or ImportOutcomeKind.Duplicate or ImportOutcomeKind.Unchanged or ImportOutcomeKind.NewVersion)
        {
            await MoveInboxFileAsync(db, source, fullPath, relativePath, outcome.DocumentId, ct);
        }
        return outcome;
    }

    /// <summary>Import einer hochgeladenen Datei (temporäre Datei wird übernommen bzw. gelöscht).</summary>
    public async Task<ImportOutcome> ImportUploadAsync(string tempFile, string originalFileName, Guid? userId, CancellationToken ct)
    {
        try
        {
            var settings = await settingsService.GetAsync(ct);
            var fileName = TextNormalizer.SafeFileName(Path.GetFileName(originalFileName.Replace('\\', '/')));
            var format = FileFormats.FromFileName(fileName);
            if (format is null) return new ImportOutcome(ImportOutcomeKind.Rejected, null, $"Das Format „{Path.GetExtension(fileName)}“ wird nicht unterstützt.");
            var info = new FileInfo(tempFile);
            if (info.Length == 0) return new ImportOutcome(ImportOutcomeKind.Rejected, null, "Die Datei ist leer.");
            if (info.Length > (long)settings.Processing.MaxFileSizeMb * 1024 * 1024)
                return new ImportOutcome(ImportOutcomeKind.Rejected, null, $"Die Datei ist größer als {settings.Processing.MaxFileSizeMb} MB.");

            var signatureError = await CheckSignatureAsync(tempFile, format.Format, ct);
            if (signatureError is not null) return new ImportOutcome(ImportOutcomeKind.Rejected, null, signatureError);

            var (sha256, size) = await FileStore.HashFileAsync(tempFile, ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var uploads = await GetUploadSourceAsync(db, ct);
            var relativePath = $"{DateTimeOffset.Now:yyyy-MM}/{fileName}";
            var existing = await db.Documents.FirstOrDefaultAsync(d => d.Sha256 == sha256, ct);
            if (existing is not null)
            {
                var restored = existing.DeletedAt is not null;
                existing.DeletedAt = null;
                if (existing.StoragePath is null || !store.Exists(existing.StoragePath))
                    existing.StoragePath = store.AdoptTempFile(tempFile, sha256, Path.GetExtension(fileName));
                db.Versions.Add(new DocumentVersion
                {
                    DocumentId = existing.Id, Kind = "duplicate-found", SourceId = uploads.Id, RelativePath = relativePath, Sha256 = sha256,
                });
                await db.SaveChangesAsync(ct);
                await notifier.DocumentChangedAsync(existing.Id, restored ? "restored" : "duplicate", ct: ct);
                return restored
                    ? new ImportOutcome(ImportOutcomeKind.Restored, existing.Id, "Das Dokument war gelöscht und wurde wiederhergestellt.")
                    : new ImportOutcome(ImportOutcomeKind.Duplicate, existing.Id, $"Dieses Dokument ist bereits vorhanden: „{existing.Title}“.");
            }

            var document = NewDocument(sha256, size, format, fileName, DateTimeOffset.UtcNow, settings);
            document.StoragePath = store.AdoptTempFile(tempFile, sha256, Path.GetExtension(fileName));
            db.Documents.Add(document);
            db.Locations.Add(new DocumentLocation
            {
                DocumentId = document.Id, SourceId = uploads.Id, RelativePath = relativePath, SizeBytes = size, FileModifiedAt = DateTimeOffset.UtcNow,
            });
            db.Versions.Add(new DocumentVersion { DocumentId = document.Id, Kind = "imported", SourceId = uploads.Id, RelativePath = relativePath, Sha256 = sha256 });
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Import, StepStatus.Succeeded, "upload", null, $"Hochgeladen: {fileName}", 0, ct,
                new { userId });
            if (!await TrySaveNewAsync(db, ct))
                return new ImportOutcome(ImportOutcomeKind.Duplicate, (await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Sha256 == sha256, ct))?.Id,
                    "Dieses Dokument wurde gerade parallel importiert.");

            await AfterNewDocumentAsync(document, JobPriority.Upload, ct);
            return new ImportOutcome(ImportOutcomeKind.Imported, document.Id, "Hochgeladen.");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private async Task<ImportOutcome> CreateDocumentAsync(DmsDbContext db, DocumentSource source, string fullPath, string relativePath, string fileName,
        string sha256, long size, DateTimeOffset modified, FormatInfo format, int priority, DmsSettings settings, CancellationToken ct)
    {
        var document = NewDocument(sha256, size, format, fileName, modified, settings);
        TryReadCreationTime(fullPath, document);
        var signatureError = await CheckSignatureAsync(fullPath, format.Format, ct);
        if (signatureError is not null)
        {
            // Beschädigte oder falsch benannte Dateien bleiben sichtbar (Fehlerliste), werden aber nicht weiterverarbeitet.
            document.Status = DocumentStatus.Failed;
            document.ErrorMessage = signatureError;
            document.OcrStatus = OcrStatus.NotApplicable;
            document.AiStatus = AiStatus.Skipped;
            document.EmbeddingStatus = AiStatus.Skipped;
        }

        if (source.Kind == SourceKind.Inbox || source.KeepManagedCopy)
            document.StoragePath = await store.StoreOriginalAsync(fullPath, sha256, Path.GetExtension(fileName), ct);

        db.Documents.Add(document);
        if (!(source.Kind == SourceKind.Inbox && source.AfterImport == InboxAfterImport.MoveToProcessed))
        {
            db.Locations.Add(new DocumentLocation
            {
                DocumentId = document.Id, SourceId = source.Id, RelativePath = relativePath, SizeBytes = size, FileModifiedAt = modified,
            });
        }
        db.Versions.Add(new DocumentVersion { DocumentId = document.Id, Kind = "imported", SourceId = source.Id, RelativePath = relativePath, Sha256 = sha256 });
        await StepTracker.RecordAsync(db, document.Id, PipelineStep.Import, signatureError is null ? StepStatus.Succeeded : StepStatus.Failed,
            source.Kind.ToString().ToLowerInvariant(), null, signatureError ?? $"Importiert aus „{source.Name}“: {relativePath}", 0, ct);
        if (!await TrySaveNewAsync(db, ct))
            throw new InvalidOperationException("Gleicher Inhalt wurde parallel importiert – erneuter Versuch.");

        if (signatureError is not null)
        {
            logger.LogWarning("{Path}: {Error}", relativePath, signatureError);
            await indexer.RefreshSearchVectorAsync(document.Id, ct);
            QuarantineIfInbox(source, fullPath, relativePath, "Signatur");
            await notifier.DocumentChangedAsync(document.Id, "failed", (int)document.Status, ct);
            return new ImportOutcome(ImportOutcomeKind.Rejected, document.Id, signatureError);
        }
        await AfterNewDocumentAsync(document, priority, ct);
        using (logger.BeginScope(new Dictionary<string, object> { ["DocumentId"] = document.Id }))
            logger.LogInformation("Importiert: {Path} ({Size:N0} Byte) aus {Source}.", relativePath, size, source.Name);
        return new ImportOutcome(ImportOutcomeKind.Imported, document.Id, "Importiert.");
    }

    /// <summary>Neuer Inhalt an einem bekannten Speicherort (Datei wurde bearbeitet oder ersetzt).</summary>
    private async Task<ImportOutcome> HandleChangedContentAsync(DmsDbContext db, DocumentSource source, DocumentLocation location, Document? existing,
        string fullPath, string relativePath, string sha256, long size, DateTimeOffset modified, FormatInfo format, int priority, DmsSettings settings,
        CancellationToken ct)
    {
        var previous = location.Document!;
        var previousHasOtherLocations = await db.Locations.AnyAsync(l => l.DocumentId == previous.Id && l.Id != location.Id && l.Status == LocationStatus.Present, ct);

        if (existing is not null)
        {
            // Der neue Inhalt ist bereits als anderes Dokument bekannt: Speicherort dorthin umhängen.
            location.DocumentId = existing.Id;
            Touch(location, size, modified);
            db.Versions.Add(new DocumentVersion { DocumentId = existing.Id, Kind = "duplicate-found", SourceId = source.Id, RelativePath = relativePath, Sha256 = sha256 });
            db.Versions.Add(new DocumentVersion { DocumentId = previous.Id, Kind = "replaced-by", SourceId = source.Id, RelativePath = relativePath, RelatedDocumentId = existing.Id, Sha256 = sha256 });
            await db.SaveChangesAsync(ct);
            await indexer.RefreshSearchVectorAsync(existing.Id, ct);
            await indexer.RefreshSearchVectorAsync(previous.Id, ct);
            return new ImportOutcome(ImportOutcomeKind.Duplicate, existing.Id, "Neuer Inhalt entspricht einem vorhandenen Dokument.");
        }

        if (!previousHasOtherLocations && previous.DeletedAt is null)
        {
            // Bearbeitete Datei: dasselbe logische Dokument, neue Version. Manuelle Angaben bleiben erhalten.
            var previousSha = previous.Sha256;
            previous.Sha256 = sha256;
            previous.SizeBytes = size;
            previous.Format = format.Format;
            previous.MimeType = format.MimeType;
            previous.FileModifiedAt = modified;
            previous.UpdatedAt = DateTimeOffset.UtcNow;
            previous.ErrorMessage = null;
            previous.Status = DocumentStatus.Pending;
            previous.OcrStatus = OcrStatus.Pending;
            DocumentLifecycle.InitializeAiStatus(previous, settings);
            if (source.KeepManagedCopy || source.Kind == SourceKind.Inbox)
                previous.StoragePath = await store.StoreOriginalAsync(fullPath, sha256, Path.GetExtension(fullPath), ct);
            Touch(location, size, modified);
            db.Versions.Add(new DocumentVersion { DocumentId = previous.Id, Kind = "new-version", SourceId = source.Id, RelativePath = relativePath, Sha256 = previousSha });
            await StepTracker.RecordAsync(db, previous.Id, PipelineStep.Import, StepStatus.Succeeded, source.Kind.ToString().ToLowerInvariant(), null,
                "Neue Version erkannt", 0, ct);
            await db.SaveChangesAsync(ct);
            await queue.EnqueueAsync(new EnqueueRequest(JobType.Extract, previous.Id, Priority: priority, Payload: new JobPayload { Force = true, Reason = "new-version" }), ct);
            await notifier.DocumentChangedAsync(previous.Id, "new-version", (int)previous.Status, ct);
            logger.LogInformation("Neue Version von {Path} erkannt.", relativePath);
            return new ImportOutcome(ImportOutcomeKind.NewVersion, previous.Id, "Neue Version erkannt.");
        }

        // Die alte Fassung existiert noch an anderen Orten: neuer Inhalt wird ein eigenes Dokument.
        var document = NewDocument(sha256, size, format, Path.GetFileName(fullPath), modified, settings);
        if (source.KeepManagedCopy || source.Kind == SourceKind.Inbox)
            document.StoragePath = await store.StoreOriginalAsync(fullPath, sha256, Path.GetExtension(fullPath), ct);
        db.Documents.Add(document);
        location.DocumentId = document.Id;
        Touch(location, size, modified);
        db.Versions.Add(new DocumentVersion { DocumentId = document.Id, Kind = "new-version", SourceId = source.Id, RelativePath = relativePath, RelatedDocumentId = previous.Id, Sha256 = sha256 });
        db.Versions.Add(new DocumentVersion { DocumentId = previous.Id, Kind = "replaced-by", SourceId = source.Id, RelativePath = relativePath, RelatedDocumentId = document.Id, Sha256 = sha256 });
        await StepTracker.RecordAsync(db, document.Id, PipelineStep.Import, StepStatus.Succeeded, source.Kind.ToString().ToLowerInvariant(), null,
            $"Neue Version von „{previous.Title}“", 0, ct);
        if (!await TrySaveNewAsync(db, ct)) throw new InvalidOperationException("Gleicher Inhalt wurde parallel importiert – erneuter Versuch.");
        await indexer.RefreshSearchVectorAsync(previous.Id, ct);
        await AfterNewDocumentAsync(document, priority, ct);
        return new ImportOutcome(ImportOutcomeKind.NewVersion, document.Id, "Neue Version als eigenes Dokument angelegt.");
    }

    /// <summary>Bekannter Inhalt an neuem Ort: Duplikat oder verschobene/umbenannte Datei.</summary>
    private async Task<ImportOutcome> HandleKnownContentAsync(DmsDbContext db, DocumentSource source, Document existing, string relativePath,
        long size, DateTimeOffset modified, CancellationToken ct)
    {
        if (existing.DeletedAt is not null)
        {
            // Im DMS gelöscht: Speicherort merken (damit der Scan die Datei nicht ständig neu meldet), aber nicht wiederherstellen.
            db.Locations.Add(new DocumentLocation { DocumentId = existing.Id, SourceId = source.Id, RelativePath = relativePath, SizeBytes = size, FileModifiedAt = modified });
            await db.SaveChangesAsync(ct);
            return new ImportOutcome(ImportOutcomeKind.Skipped, existing.Id, "Das Dokument wurde im DMS gelöscht und wird nicht erneut importiert.");
        }

        var candidates = await db.Locations.Include(l => l.Source)
            .Where(l => l.DocumentId == existing.Id && l.SourceId == source.Id).ToListAsync(ct);
        var moved = candidates.FirstOrDefault(l => documentFiles.TryResolveLocation(l.Source, l.RelativePath) is null);
        if (moved is not null)
        {
            var previousPath = moved.RelativePath;
            var sameFolder = string.Equals(Path.GetDirectoryName(previousPath), Path.GetDirectoryName(relativePath), StringComparison.Ordinal);
            moved.RelativePath = relativePath;
            moved.Status = LocationStatus.Present;
            moved.MissingSince = null;
            Touch(moved, size, modified);
            db.Versions.Add(new DocumentVersion
            {
                DocumentId = existing.Id, Kind = sameFolder ? "renamed" : "moved", SourceId = source.Id, RelativePath = relativePath,
                PreviousRelativePath = previousPath, Sha256 = existing.Sha256,
            });
            await db.SaveChangesAsync(ct);
            await indexer.RefreshSearchVectorAsync(existing.Id, ct);
            await notifier.DocumentChangedAsync(existing.Id, "moved", ct: ct);
            logger.LogInformation("{Previous} wurde nach {Path} {Kind}.", previousPath, relativePath, sameFolder ? "umbenannt" : "verschoben");
            return new ImportOutcome(ImportOutcomeKind.Moved, existing.Id, sameFolder ? "Umbenannt." : "Verschoben.");
        }

        if (!(source.Kind == SourceKind.Inbox && source.AfterImport == InboxAfterImport.MoveToProcessed))
            db.Locations.Add(new DocumentLocation { DocumentId = existing.Id, SourceId = source.Id, RelativePath = relativePath, SizeBytes = size, FileModifiedAt = modified });
        db.Versions.Add(new DocumentVersion { DocumentId = existing.Id, Kind = "duplicate-found", SourceId = source.Id, RelativePath = relativePath, Sha256 = existing.Sha256 });
        await db.SaveChangesAsync(ct);
        await indexer.RefreshSearchVectorAsync(existing.Id, ct);
        await notifier.DocumentChangedAsync(existing.Id, "duplicate", ct: ct);
        return new ImportOutcome(ImportOutcomeKind.Duplicate, existing.Id, "Duplikat: identischer Inhalt ist bereits vorhanden.");
    }

    private static Document NewDocument(string sha256, long size, FormatInfo format, string fileName, DateTimeOffset modified, DmsSettings settings)
    {
        var document = new Document
        {
            Sha256 = sha256,
            SizeBytes = size,
            Format = format.Format,
            MimeType = format.MimeType,
            Extension = FileStore.NormalizeExtension(Path.GetExtension(fileName)),
            OriginalFileName = fileName,
            Title = DocumentLifecycle.TitleFromFileName(fileName),
            FileModifiedAt = modified,
            Status = DocumentStatus.Pending,
            OcrStatus = OcrStatus.Pending,
        };
        DocumentLifecycle.InitializeAiStatus(document, settings);
        return document;
    }

    private async Task AfterNewDocumentAsync(Document document, int priority, CancellationToken ct)
    {
        await indexer.RefreshSearchVectorAsync(document.Id, ct);
        await queue.EnqueueAsync(new EnqueueRequest(JobType.Extract, document.Id, Priority: priority), ct);
        await notifier.DocumentChangedAsync(document.Id, "imported", (int)document.Status, ct);
    }

    private static async Task<bool> TrySaveNewAsync(DmsDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static void Touch(DocumentLocation location, long size, DateTimeOffset modified)
    {
        location.SizeBytes = size;
        location.FileModifiedAt = modified;
        location.LastSeenAt = DateTimeOffset.UtcNow;
        location.Status = LocationStatus.Present;
        location.MissingSince = null;
    }

    private static void TryReadCreationTime(string path, Document document)
    {
        try
        {
            var created = File.GetCreationTimeUtc(path);
            if (created.Year > 1980 && created <= DateTime.UtcNow) document.FileCreatedAt = new DateTimeOffset(created, TimeSpan.Zero);
        }
        catch (IOException)
        {
        }
    }

    private static async Task<string?> CheckSignatureAsync(string path, FileFormat format, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return FileFormats.ValidateSignature(format, buffer.AsSpan(0, read));
    }

    private async Task<DocumentSource> GetUploadSourceAsync(DmsDbContext db, CancellationToken ct)
    {
        var uploads = await db.Sources.FirstOrDefaultAsync(s => s.IsSystem && s.Kind == SourceKind.Managed, ct);
        if (uploads is not null) return uploads;
        uploads = new DocumentSource
        {
            Name = UploadSourceName, Kind = SourceKind.Managed, RootPath = store.AreaRoot(FileStore.OriginalsArea), IsSystem = true,
            WatchChanges = false, Recursive = false, ScanIntervalMinutes = 0, Status = SourceStatus.Online,
        };
        db.Sources.Add(uploads);
        await db.SaveChangesAsync(ct);
        return uploads;
    }

    private async Task MoveInboxFileAsync(DmsDbContext db, DocumentSource source, string fullPath, string relativePath, Guid? documentId, CancellationToken ct)
    {
        try
        {
            var target = store.MoveIntoArea(fullPath, FileStore.ProcessedArea, relativePath);
            var stale = await db.Locations.Where(l => l.SourceId == source.Id && l.RelativePath == relativePath).ToListAsync(ct);
            db.Locations.RemoveRange(stale);
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Eingangsdatei {Path} wurde nach {Target} verschoben.", relativePath, target);
            if (documentId is { } id) await notifier.DocumentChangedAsync(id, "inbox-moved", ct: ct);
        }
        catch (IOException ex)
        {
            logger.LogWarning("Eingangsdatei {Path} konnte nicht verschoben werden: {Message}", relativePath, ex.Message);
        }
    }

    private void QuarantineIfInbox(DocumentSource source, string fullPath, string relativePath, string reason)
    {
        if (source.Kind != SourceKind.Inbox || source.AfterImport != InboxAfterImport.MoveToProcessed) return;
        try
        {
            var target = store.MoveIntoArea(fullPath, FileStore.QuarantineArea, relativePath);
            logger.LogWarning("Eingangsdatei {Path} in Quarantäne verschoben ({Reason}): {Target}", relativePath, reason, target);
        }
        catch (IOException ex)
        {
            logger.LogWarning("Quarantäne für {Path} fehlgeschlagen: {Message}", relativePath, ex.Message);
        }
    }

    internal static string Serialize(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
}
