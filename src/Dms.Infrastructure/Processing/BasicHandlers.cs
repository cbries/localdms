using System.Diagnostics;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Processing;

public sealed class ScanSourceHandler(SourceScanner scanner) : IJobHandler
{
    public JobType Type => JobType.ScanSource;

    public async Task HandleAsync(JobExecutionContext context, CancellationToken ct)
    {
        var sourceId = context.Job.SourceId ?? throw new PermanentJobException("Scan-Job ohne Quelle.");
        await scanner.ScanAsync(sourceId, context.Payload.FullScan != false, context.Payload.Paths,
            (message, percent) => context.ReportAsync(message, percent, ct), ct);
    }
}

public sealed class ImportHandler(DocumentImporter importer, ILogger<ImportHandler> logger) : IJobHandler
{
    public JobType Type => JobType.Import;

    public async Task HandleAsync(JobExecutionContext context, CancellationToken ct)
    {
        var sourceId = context.Job.SourceId ?? throw new PermanentJobException("Import-Job ohne Quelle.");
        var path = context.Payload.Path ?? throw new PermanentJobException("Import-Job ohne Pfad.");
        var outcome = await importer.ImportFromSourceAsync(sourceId, path, context.Job.Priority, ct);
        if (outcome.Kind is ImportOutcomeKind.Skipped or ImportOutcomeKind.Rejected)
            logger.LogInformation("Import {Path}: {Message}", path, outcome.Message);
    }
}

/// <summary>Erzeugt das Vorschaubild der ersten Seite (aus OCR-, Vorschau- oder Original-PDF).</summary>
public sealed class ThumbnailHandler(
    IDbContextFactory<DmsDbContext> dbFactory,
    DocumentFiles files,
    FileStore store,
    ThumbnailService thumbnails,
    Notifier notifier) : IJobHandler
{
    public JobType Type => JobType.Thumbnail;

    public async Task HandleAsync(JobExecutionContext context, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == context.DocumentId, ct);
        if (document is null || document.DeletedAt is not null) return;
        if (!context.Force && document.ThumbnailPath is not null && store.Exists(document.ThumbnailPath)) return;

        var watch = Stopwatch.StartNew();
        var pdf = await files.ResolveViewPdfAsync(db, document, ct);
        if (pdf is null)
        {
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Thumbnail, StepStatus.Skipped, null, null,
                "Kein PDF vorhanden – die Oberfläche zeigt ein Formatsymbol bzw. das Bild selbst.", watch.ElapsedMilliseconds, ct);
            await db.SaveChangesAsync(ct);
            return;
        }

        var workDir = store.CreateTempDirectory("thumb");
        try
        {
            var png = await thumbnails.RenderPageAsync(pdf, 1, ThumbnailService.ThumbnailSize, Path.Combine(workDir, "thumb"), ct);
            if (png is null)
            {
                await StepTracker.RecordAsync(db, document.Id, PipelineStep.Thumbnail, StepStatus.Failed, "pdftoppm", null,
                    "Vorschaubild konnte nicht erzeugt werden.", watch.ElapsedMilliseconds, ct);
                await db.SaveChangesAsync(ct);
                return;
            }
            var stored = FileStore.ThumbnailStoredPath(document.Id);
            File.Copy(png, store.EnsureParent(stored), overwrite: true);
            // Gezielte Spaltenänderung statt Concurrency-geprüftem Speichern: parallele Änderungen (KI-Analyse, Nutzer)
            // am selben Dokument sollen das Vorschaubild nicht scheitern lassen.
            await db.Documents.Where(d => d.Id == document.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ThumbnailPath, stored), ct);
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Thumbnail, StepStatus.Succeeded, "pdftoppm", null, null, watch.ElapsedMilliseconds, ct);
            await db.SaveChangesAsync(ct);
            await notifier.DocumentChangedAsync(document.Id, "thumbnail", ct: ct);
        }
        finally
        {
            store.TryDeleteDirectory(workDir);
        }
    }
}
