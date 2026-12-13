using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Processing;

/// <summary>
/// Text-Extraktion, OCR und Indexierung. Danach ist das Dokument durchsuchbar; KI-Analyse, Embeddings und Vorschaubild
/// werden als eigene Jobs eingeplant, damit ein langsames Modell die Texterkennung nicht blockiert.
/// </summary>
public sealed class ExtractHandler(
    IDbContextFactory<DmsDbContext> dbFactory,
    DocumentFiles files,
    FileStore store,
    ExtractorRegistry extractors,
    OcrService ocr,
    LibreOfficeConverter libreOffice,
    DocumentIndexer indexer,
    JobQueue queue,
    Notifier notifier,
    ILogger<ExtractHandler> logger) : IJobHandler
{
    /// <summary>Konvertierter PDF-Text muss mindestens diesen Anteil des direkt extrahierten Texts enthalten, um ihn zu ersetzen.</summary>
    private const double ConvertedTextRatio = 0.8;

    public JobType Type => JobType.Extract;

    public async Task HandleAsync(JobExecutionContext context, CancellationToken ct)
    {
        var settings = context.Settings;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == context.DocumentId, ct);
        if (document is null || document.DeletedAt is not null) return;

        if (!context.Force && document.Status is DocumentStatus.Searchable or DocumentStatus.Completed
                           && await StepTracker.IsCurrentAsync(db, document.Id, PipelineStep.Index, ct))
        {
            await ScheduleFollowUpsAsync(document, context, settings, ct);
            return;
        }

        var original = await files.ResolveOriginalAsync(db, document, ct);
        if (original is null)
        {
            var offline = await db.Locations.AnyAsync(l => l.DocumentId == document.Id && l.Status == LocationStatus.Present
                                                           && l.Source!.Status == SourceStatus.Offline, ct);
            if (offline) throw new DeferJobException(TimeSpan.FromMinutes(15), "Die Quelle ist offline – Verarbeitung wird später fortgesetzt.");
            throw new DocumentProcessingException("Die Originaldatei ist nicht mehr erreichbar (verschoben, gelöscht oder verändert).", DocumentProcessingException.Missing);
        }

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["DocumentId"] = document.Id, ["JobId"] = context.Job.Id });
        var total = Stopwatch.StartNew();
        var reviewOcr = context.Payload.Reason == "ocr-review";
        if (context.Force && !reviewOcr)
        {
            store.DeleteDerived(document.Id);
            document.OcrPdfPath = null;
            document.PreviewPdfPath = null;
            document.ThumbnailPath = null;
            DocumentLifecycle.InitializeAiStatus(document, settings);
        }
        else if (reviewOcr)
        {
            DocumentLifecycle.InitializeAiStatus(document, settings);
        }
        document.Status = DocumentStatus.Processing;
        document.ErrorMessage = null;
        await db.SaveChangesAsync(ct);
        await notifier.DocumentChangedAsync(document.Id, "processing", (int)document.Status, ct);

        var extractStep = await StepTracker.StartAsync(db, document.Id, PipelineStep.Extract, ct);
        var workDir = store.CreateTempDirectory("extract");
        try
        {
            var previousPages = reviewOcr
                ? await db.Pages.AsNoTracking().Where(p => p.DocumentId == document.Id).OrderBy(p => p.PageNumber)
                    .Select(p => new ExtractedPage(p.PageNumber, p.Text, p.Source, p.OcrConfidence)).ToListAsync(ct)
                : null;
            var hadTextLayer = document.HasTextLayer;
            await context.ReportAsync("Text wird extrahiert …", 5, ct);
            var outcome = document.Format switch
            {
                FileFormat.Pdf => await ProcessPdfAsync(original, document, settings, workDir, context, ct),
                FileFormat.Image => await ProcessImageAsync(original, document, settings, workDir, context, ct),
                FileFormat.LegacyOffice or FileFormat.Rtf => await ProcessConvertedOnlyAsync(original, document, settings, workDir, context, ct),
                _ => await ProcessExtractorAsync(original, document, settings, workDir, context, ct),
            };

            if (previousPages is not null)
            {
                var targets = context.Payload.Pages?.ToHashSet() ?? [];
                var previous = previousPages.ToDictionary(p => p.PageNumber);
                foreach (var page in outcome.Pages.Where(p => targets.Contains(p.PageNumber) && p.Source == PageTextSource.Ocr))
                {
                    if (!previous.TryGetValue(page.PageNumber, out var old) || !string.IsNullOrWhiteSpace(page.Text) || string.IsNullOrWhiteSpace(old.Text))
                        previous[page.PageNumber] = page;
                }
                outcome.Pages.Clear();
                outcome.Pages.AddRange(previous.Values.OrderBy(p => p.PageNumber));
                document.HasTextLayer |= hadTextLayer;
            }

            StepTracker.Finish(extractStep, StepStatus.Succeeded, outcome.Engine, outcome.EngineVersion,
                outcome.Notes.Count > 0 ? string.Join(" ", outcome.Notes.Take(5)) : null,
                new { pages = outcome.Pages.Count, chars = outcome.Pages.Sum(p => p.Text.Length), notes = outcome.Notes.Take(20) });
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Ocr, outcome.OcrStep, outcome.OcrEngine, outcome.OcrEngineVersion,
                outcome.OcrMessage, outcome.OcrDurationMs, ct, new { pages = outcome.OcrPages });

            ApplyMetadata(document, outcome);
            await context.ReportAsync("Index wird aufgebaut …", 85, ct);
            var indexWatch = Stopwatch.StartNew();
            var stats = await indexer.IndexAsync(db, document, outcome.Pages, ct);
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Index, StepStatus.Succeeded, "postgres-fts", await indexer.CurrentChunkingKeyAsync(ct),
                $"{stats.Pages} Seiten, {stats.Chunks} Abschnitte, {stats.Identifiers} Kennungen, {stats.LowConfidencePages} OCR-Seiten mit niedriger Confidence ausgeschlossen",
                indexWatch.ElapsedMilliseconds, ct,
                new { stats.Pages, stats.Chunks, stats.Identifiers, stats.Characters, stats.LowConfidencePages, stats.Language, quality = stats.Quality.ToString() });

            document.Status = DocumentStatus.Searchable;
            if (stats.Characters == 0 && document.OcrStatus is OcrStatus.Failed)
            {
                document.Status = DocumentStatus.Failed;
                document.ErrorMessage = outcome.OcrMessage ?? "Es konnte kein Text erkannt werden.";
            }
            else if (stats.Characters == 0)
            {
                document.ErrorMessage = stats.LowConfidencePages > 0
                    ? "OCR-Text vorhanden, aber wegen niedriger Confidence nicht indexiert. Bitte OCR-Qualität prüfen."
                    : "Das Dokument enthält keinen erkennbaren Text.";
            }
            if (document.Status == DocumentStatus.Failed || stats.Characters == 0)
            {
                // Ohne Text lohnt keine KI-Analyse; das Dokument bleibt über Dateiname und Pfad auffindbar.
                if (document.AiStatus == AiStatus.Pending) document.AiStatus = AiStatus.Skipped;
                if (document.EmbeddingStatus == AiStatus.Pending) document.EmbeddingStatus = AiStatus.Skipped;
            }
            document.UpdatedAt = DateTimeOffset.UtcNow;
            DocumentLifecycle.MarkCompletedIfDone(document);
            await db.SaveChangesAsync(ct);

            await ScheduleFollowUpsAsync(document, context, settings, ct);
            await notifier.DocumentChangedAsync(document.Id, "processed", (int)document.Status, ct);
            logger.LogInformation("Text extrahiert: {Pages} Seiten, {Chars:N0} Zeichen, OCR {Ocr} ({Duration} ms).",
                stats.Pages, stats.Characters, document.OcrStatus, total.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StepTracker.Finish(extractStep, StepStatus.Failed, message: ex.Message);
            await SaveQuietlyAsync(db, ct);
            throw;
        }
        finally
        {
            store.TryDeleteDirectory(workDir);
        }
    }

    public async Task OnFailedAsync(JobExecutionContext context, string error, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == context.DocumentId, ct);
        if (document is null) return;
        document.Status = DocumentStatus.Failed;
        document.ErrorMessage = TextNormalizer.Truncate(error, 2000);
        if (document.OcrStatus == OcrStatus.Pending) document.OcrStatus = OcrStatus.NotApplicable;
        if (document.AiStatus == AiStatus.Pending) document.AiStatus = AiStatus.Skipped;
        if (document.EmbeddingStatus == AiStatus.Pending) document.EmbeddingStatus = AiStatus.Skipped;
        await db.SaveChangesAsync(ct);
        await indexer.RefreshSearchVectorAsync(document.Id, ct);
        await notifier.DocumentChangedAsync(document.Id, "failed", (int)document.Status, ct);
    }

    private async Task ScheduleFollowUpsAsync(Document document, JobExecutionContext context, DmsSettings settings, CancellationToken ct)
    {
        var priority = context.Job.Priority;
        var requests = new List<EnqueueRequest>();
        if (settings.Processing.GenerateThumbnails && (document.ThumbnailPath is null || context.Force))
            requests.Add(new EnqueueRequest(JobType.Thumbnail, document.Id, Priority: priority, Payload: context.Force ? new JobPayload { Force = true } : null));
        if (document.AiStatus == AiStatus.Pending)
            requests.Add(new EnqueueRequest(JobType.Classify, document.Id, Priority: priority, Payload: context.Force ? new JobPayload { Force = true } : null));
        if (document.EmbeddingStatus == AiStatus.Pending)
            requests.Add(new EnqueueRequest(JobType.Embed, document.Id, Priority: priority - 1, Payload: context.Force ? new JobPayload { Force = true } : null));
        if (requests.Count > 0) await queue.EnqueueManyAsync(requests, ct);
    }

    private async Task<ExtractOutcome> ProcessPdfAsync(string original, Document document, DmsSettings settings, string workDir,
        JobExecutionContext context, CancellationToken ct)
    {
        var meta = new ExtractionResult { Engine = "PdfPig" };
        List<PdfPageInfo> pages;
        try
        {
            pages = PdfTextExtractor.ReadPages(original, ct, meta);
        }
        catch (DocumentProcessingException ex) when (ex.Reason == DocumentProcessingException.Corrupt && settings.Ocr.Enabled && settings.Ocr.Mode != OcrMode.Never)
        {
            // Beschädigte PDFs lassen sich oft über OCRmyPDF (pikepdf/qpdf) reparieren und komplett neu erkennen.
            logger.LogWarning("PDF konnte nicht gelesen werden ({Message}) – Reparaturversuch per OCR.", ex.Message);
            var repair = await ocr.OcrPdfAsync(original, [], false, 0, settings, workDir, forceAll: true, ct);
            if (repair.OutputPdf is null || repair.Status is not (OcrStatus.Completed or OcrStatus.Partial)) throw;
            var repaired = PdfTextExtractor.ReadPages(repair.OutputPdf, ct, meta);
            var outcome = new ExtractOutcome("PdfPig", meta.EngineVersion)
            {
                OcrStep = StepStatus.Succeeded, OcrEngine = repair.Engine, OcrEngineVersion = repair.EngineVersion, OcrPages = repaired.Count,
            };
            outcome.Pages.AddRange(repaired.Select(p => new ExtractedPage(p.PageNumber, p.Text, PageTextSource.Ocr)));
            outcome.Notes.Add("Beschädigtes PDF wurde per OCR repariert.");
            document.OcrStatus = OcrStatus.Completed;
            document.OcrPdfPath = SaveDerived(document.Id, repair.OutputPdf, "ocr.pdf");
            document.HasTextLayer = true;
            document.PageCount = repaired.Count;
            return outcome;
        }

        var result = new ExtractOutcome("PdfPig", typeof(UglyToad.PdfPig.PdfDocument).Assembly.GetName().Version?.ToString(3));
        result.Notes.AddRange(meta.Notes);
        result.Metadata = meta.Metadata;
        result.CreatedAt = meta.CreatedAt;
        document.PageCount = pages.Count;
        document.HasTextLayer = pages.Any(p => p.Quality.Quality >= TextQuality.Fair);
        var texts = pages.ToDictionary(p => p.PageNumber, p => new ExtractedPage(p.PageNumber, p.Text, p.Text.Length > 0 ? PageTextSource.Embedded : PageTextSource.None));

        var ocrEnabled = settings.Ocr.Enabled && settings.Ocr.Mode != OcrMode.Never;
        var forceAll = context.Payload.Reason == "ocr" ||
                       settings.Ocr.Mode == OcrMode.Always && context.Payload.Reason != "ocr-review";
        var reviewPages = context.Payload.Reason == "ocr-review" ? context.Payload.Pages?.Where(p => p > 0).Distinct().ToHashSet() : null;
        var targets = reviewPages is { Count: > 0 } ? reviewPages.Order().ToList()
            : forceAll ? pages.Select(p => p.PageNumber).ToList()
            : pages.Where(p => p.Quality.Quality <= TextQuality.Poor).Select(p => p.PageNumber).ToList();
        if (pages.Count == 0)
        {
            targets = [1];
            forceAll = true;
        }

        if (!ocrEnabled || targets.Count == 0)
        {
            document.OcrStatus = !ocrEnabled && targets.Count > 0 ? OcrStatus.Disabled : OcrStatus.NotRequired;
            result.OcrStep = StepStatus.Skipped;
            result.OcrMessage = document.OcrStatus == OcrStatus.Disabled ? $"{targets.Count} Seiten ohne Text – OCR ist deaktiviert." : "Alle Seiten enthalten Text.";
            result.Pages.AddRange(texts.Values.OrderBy(p => p.PageNumber));
            return result;
        }

        await context.ReportAsync($"OCR für {targets.Count} von {Math.Max(pages.Count, 1)} Seiten …", 20, ct);
        var watch = Stopwatch.StartNew();
        var anyTargetHasText = targets.Any(t => texts.TryGetValue(t, out var page) && page.Text.Trim().Length > 0);
        var ocrResult = await ocr.OcrPdfAsync(original, targets, anyTargetHasText, pages.Count, settings, workDir, forceAll, ct,
            forceTesseract: context.Payload.ForceTesseract == true);
        result.OcrDurationMs = watch.ElapsedMilliseconds;
        result.OcrEngine = ocrResult.Engine;
        result.OcrEngineVersion = ocrResult.EngineVersion;
        result.OcrMessage = ocrResult.Message;
        result.OcrPages = ocrResult.OcrPages.Count;

        if (ocrResult.Status is OcrStatus.Completed or OcrStatus.Partial)
        {
            var ocrPages = (ocrResult.Pages ?? ReadOcrPdf(ocrResult.OutputPdf, ocrResult.OcrPages, ct)).ToList();
            if (settings.Ocr.Deskew && ocrResult.Engine == "ocrmypdf")
            {
                var weakPages = ocrPages.Where(OcrService.NeedsRetry).Select(p => p.PageNumber).ToList();
                var retryPages = weakPages.Take(5).ToList();
                if (weakPages.Count > retryPages.Count)
                    result.Notes.Add($"Automatische OCR-Nachbearbeitung auf {retryPages.Count} schwache Seiten begrenzt.");
                if (retryPages.Count > 0)
                {
                    var retry = await ocr.OcrPdfAsync(original, retryPages, false, pages.Count, settings, workDir, false, ct, forceTesseract: true);
                    foreach (var page in retry.Pages ?? [])
                    {
                        var index = ocrPages.FindIndex(p => p.PageNumber == page.PageNumber);
                        if (index >= 0 && OcrService.IsBetterRetry(page, ocrPages[index]))
                        {
                            ocrPages[index] = page;
                            result.OcrEngine = "ocrmypdf + tesseract";
                        }
                    }
                    if (retry.Status is OcrStatus.Failed or OcrStatus.Partial)
                        logger.LogWarning("OCR-Nachbearbeitung unvollständig: {Message}", retry.Message);
                }
            }
            var replaced = 0;
            foreach (var page in ocrPages)
            {
                texts.TryGetValue(page.PageNumber, out var current);
                if (current is null || IsBetter(page.Text, current.Text) || forceAll || reviewPages?.Contains(page.PageNumber) == true)
                {
                    texts[page.PageNumber] = page with { Source = PageTextSource.Ocr };
                    replaced++;
                }
            }
            result.OcrDurationMs = watch.ElapsedMilliseconds;
            if (ocrResult.OutputPdf is not null && File.Exists(ocrResult.OutputPdf))
            {
                document.OcrPdfPath = SaveDerived(document.Id, ocrResult.OutputPdf, "ocr.pdf");
                document.HasTextLayer = true;
            }
            document.OcrStatus = ocrResult.Status;
            result.OcrStep = StepStatus.Succeeded;
            result.Notes.Add($"OCR: {replaced} Seiten erkannt ({ocrResult.Engine}).");
        }
        else if (ocrResult.Status == OcrStatus.NotRequired)
        {
            document.OcrStatus = OcrStatus.NotRequired;
            result.OcrStep = StepStatus.Skipped;
        }
        else
        {
            document.OcrStatus = OcrStatus.Failed;
            result.OcrStep = StepStatus.Failed;
            logger.LogWarning("OCR fehlgeschlagen: {Message}", ocrResult.Message);
        }
        result.Pages.AddRange(texts.Values.OrderBy(p => p.PageNumber));
        return result;
    }

    private async Task<ExtractOutcome> ProcessImageAsync(string original, Document document, DmsSettings settings, string workDir,
        JobExecutionContext context, CancellationToken ct)
    {
        var result = new ExtractOutcome("Bild", null);
        if (ImageInfo.TryGetSize(original) is { } size)
        {
            result.Metadata["image_width"] = size.Width;
            result.Metadata["image_height"] = size.Height;
        }
        document.PageCount = 1;
        if (!settings.Ocr.Enabled || settings.Ocr.Mode == OcrMode.Never)
        {
            document.OcrStatus = OcrStatus.Disabled;
            result.OcrStep = StepStatus.Skipped;
            result.OcrMessage = "OCR ist deaktiviert.";
            result.Pages.Add(new ExtractedPage(1, string.Empty, PageTextSource.None));
            return result;
        }

        await context.ReportAsync("Texterkennung (OCR) …", 20, ct);
        var watch = Stopwatch.StartNew();
        var ocrResult = await ocr.OcrImageAsync(original, settings, workDir, ct, forceTesseract: context.Payload.ForceTesseract == true);
        result.OcrDurationMs = watch.ElapsedMilliseconds;
        result.OcrEngine = ocrResult.Engine;
        result.OcrEngineVersion = ocrResult.EngineVersion;
        result.OcrMessage = ocrResult.Message;
        if (ocrResult.Status is OcrStatus.Completed or OcrStatus.Partial)
        {
            var pages = (ocrResult.Pages ?? ReadOcrPdf(ocrResult.OutputPdf, [], ct)).ToList();
            if (settings.Ocr.Deskew && ocrResult.Engine == "ocrmypdf" && pages.Count > 0 && OcrService.NeedsRetry(pages[0]))
            {
                var retry = await ocr.OcrImageAsync(original, settings, workDir, ct, forceTesseract: true);
                if (retry.Pages?.FirstOrDefault() is { } candidate && OcrService.IsBetterRetry(candidate, pages[0]))
                {
                    pages[0] = candidate;
                    result.OcrEngine = "ocrmypdf + tesseract";
                }
                if (retry.Status is OcrStatus.Failed or OcrStatus.Partial)
                    logger.LogWarning("OCR-Nachbearbeitung unvollständig: {Message}", retry.Message);
            }
            result.OcrDurationMs = watch.ElapsedMilliseconds;
            result.Pages.AddRange(pages.Select(p => p with { Source = PageTextSource.Ocr }));
            if (ocrResult.OutputPdf is not null && File.Exists(ocrResult.OutputPdf))
            {
                document.OcrPdfPath = SaveDerived(document.Id, ocrResult.OutputPdf, "ocr.pdf");
                document.HasTextLayer = true;
            }
            document.PageCount = Math.Max(1, result.Pages.Count);
            document.OcrStatus = ocrResult.Status;
            result.OcrStep = StepStatus.Succeeded;
            result.OcrPages = result.Pages.Count;
        }
        else
        {
            document.OcrStatus = OcrStatus.Failed;
            result.OcrStep = StepStatus.Failed;
            result.Pages.Add(new ExtractedPage(1, string.Empty, PageTextSource.None));
        }
        if (result.Pages.Count == 0) result.Pages.Add(new ExtractedPage(1, string.Empty, PageTextSource.None));
        return result;
    }

    /// <summary>Alte Office-Formate und RTF: Text über die LibreOffice-PDF-Konvertierung.</summary>
    private async Task<ExtractOutcome> ProcessConvertedOnlyAsync(string original, Document document, DmsSettings settings, string workDir,
        JobExecutionContext context, CancellationToken ct)
    {
        await context.ReportAsync("Konvertierung mit LibreOffice …", 15, ct);
        var pdf = await libreOffice.ConvertToPdfAsync(original, workDir, ct)
                  ?? throw new DocumentProcessingException(
                      $"Für {document.Extension}-Dateien wird LibreOffice benötigt (im Worker-Image enthalten, lokal nicht installiert).",
                      DocumentProcessingException.Unsupported);
        document.PreviewPdfPath = SaveDerived(document.Id, pdf, "preview.pdf");
        var pages = PdfTextExtractor.ReadPages(pdf, ct);
        var result = new ExtractOutcome("LibreOffice", null);
        result.Pages.AddRange(pages.Select(p => new ExtractedPage(p.PageNumber, p.Text, PageTextSource.Converted)));
        document.PageCount = pages.Count;
        document.OcrStatus = OcrStatus.NotApplicable;
        result.OcrStep = StepStatus.Skipped;
        if (pages.All(p => p.Quality.Quality == TextQuality.Empty) && settings.Ocr.Enabled && settings.Ocr.Mode != OcrMode.Never)
            await OcrPreviewAsync(pdf, document, settings, workDir, result, ct);
        return result;
    }

    private async Task<ExtractOutcome> ProcessExtractorAsync(string original, Document document, DmsSettings settings, string workDir,
        JobExecutionContext context, CancellationToken ct)
    {
        var extractor = extractors.Find(document.Format)
                        ?? throw new DocumentProcessingException($"Für das Format {document.Format} ist kein Extraktor vorhanden.", DocumentProcessingException.Unsupported);
        var extracted = await extractor.ExtractAsync(original, document.Format, ct);
        var result = new ExtractOutcome(extracted.Engine, extracted.EngineVersion)
        {
            Metadata = extracted.Metadata,
            Title = extracted.Title,
            CreatedAt = extracted.CreatedAt,
        };
        result.Notes.AddRange(extracted.Notes);
        result.Pages.AddRange(extracted.Pages);
        document.OcrStatus = OcrStatus.NotApplicable;
        result.OcrStep = StepStatus.Skipped;
        document.PageCount = extracted.HasRealPages ? extracted.Pages.Count : 0;

        var isOffice = document.Format is FileFormat.Docx or FileFormat.Xlsx or FileFormat.Pptx or FileFormat.Odt or FileFormat.Ods or FileFormat.Odp;
        if (!isOffice || !settings.Processing.ConvertOfficeToPdf || !await libreOffice.IsAvailableAsync(ct)) return result;

        string? pdf = null;
        try
        {
            await context.ReportAsync("Vorschau wird mit LibreOffice erzeugt …", 40, ct);
            pdf = await libreOffice.ConvertToPdfAsync(original, workDir, ct);
        }
        catch (DocumentProcessingException ex)
        {
            result.Notes.Add($"Vorschau-PDF konnte nicht erzeugt werden: {ex.Message}");
            logger.LogWarning("Vorschau-PDF konnte nicht erzeugt werden: {Message}", ex.Message);
        }
        if (pdf is null) return result;
        document.PreviewPdfPath = SaveDerived(document.Id, pdf, "preview.pdf");

        var extractedChars = extracted.Pages.Sum(p => p.Text.Length);
        List<PdfPageInfo> pdfPages;
        try
        {
            pdfPages = PdfTextExtractor.ReadPages(pdf, ct);
        }
        catch (DocumentProcessingException)
        {
            return result;
        }
        var pdfChars = pdfPages.Sum(p => p.Text.Length);
        if (document.Format is FileFormat.Docx or FileFormat.Odt && pdfPages.Count > 0 && pdfChars >= extractedChars * ConvertedTextRatio && pdfChars > 0)
        {
            // Echte Seitenzahlen (wie im Ausdruck) für Fundstellen und Quellenangaben.
            result.Pages.Clear();
            result.Pages.AddRange(pdfPages.Select(p => new ExtractedPage(p.PageNumber, p.Text, PageTextSource.Converted)));
            document.PageCount = pdfPages.Count;
            result.Notes.Add("Seitenaufteilung aus der PDF-Konvertierung übernommen.");
        }
        else if (extractedChars == 0 && settings.Ocr.Enabled && settings.Ocr.Mode != OcrMode.Never)
        {
            // Office-Datei enthält nur Bilder (z. B. eingefügte Scans).
            await OcrPreviewAsync(pdf, document, settings, workDir, result, ct);
        }
        if (extracted.HasRealPages is false && document.PageCount == 0) document.PageCount = pdfPages.Count;
        return result;
    }

    private async Task OcrPreviewAsync(string pdf, Document document, DmsSettings settings, string workDir, ExtractOutcome result, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var ocrDir = Path.Combine(workDir, "ocr-preview");
        Directory.CreateDirectory(ocrDir);
        var totalPages = PdfTextExtractor.CountPages(pdf);
        var ocrResult = await ocr.OcrPdfAsync(pdf, [], false, totalPages, settings, ocrDir, forceAll: true, ct);
        result.OcrDurationMs = watch.ElapsedMilliseconds;
        result.OcrEngine = ocrResult.Engine;
        result.OcrEngineVersion = ocrResult.EngineVersion;
        result.OcrMessage = ocrResult.Message;
        if (ocrResult.Status is not (OcrStatus.Completed or OcrStatus.Partial))
        {
            document.OcrStatus = OcrStatus.Failed;
            result.OcrStep = StepStatus.Failed;
            return;
        }
        var pages = ocrResult.Pages ?? ReadOcrPdf(ocrResult.OutputPdf, [], ct);
        result.Pages.Clear();
        result.Pages.AddRange(pages.Select(p => p with { Source = PageTextSource.Ocr }));
        if (ocrResult.OutputPdf is not null) document.OcrPdfPath = SaveDerived(document.Id, ocrResult.OutputPdf, "ocr.pdf");
        document.OcrStatus = ocrResult.Status;
        result.OcrStep = StepStatus.Succeeded;
        result.OcrPages = pages.Count;
    }

    private static List<ExtractedPage> ReadOcrPdf(string? pdf, IReadOnlyCollection<int> onlyPages, CancellationToken ct)
    {
        if (pdf is null || !File.Exists(pdf)) return [];
        var filter = onlyPages.Count > 0 ? onlyPages.ToHashSet() : null;
        return PdfTextExtractor.ReadPages(pdf, ct)
            .Where(p => filter is null || filter.Contains(p.PageNumber))
            .Select(p => new ExtractedPage(p.PageNumber, p.Text, PageTextSource.Ocr))
            .ToList();
    }

    /// <summary>OCR-Text ersetzt eingebetteten Text nur, wenn er nach Qualität und Umfang besser ist.</summary>
    internal static bool IsBetter(string candidate, string current)
    {
        var a = TextQualityAnalyzer.Analyze(candidate);
        var b = TextQualityAnalyzer.Analyze(current);
        if (a.Quality != b.Quality) return a.Quality > b.Quality;
        return a.Words > b.Words * 1.2;
    }

    private string SaveDerived(Guid documentId, string sourceFile, string name)
    {
        var stored = FileStore.DerivedStoredPath(documentId, name);
        var target = store.EnsureParent(stored);
        File.Copy(sourceFile, target, overwrite: true);
        return stored;
    }

    private static void ApplyMetadata(Document document, ExtractOutcome outcome)
    {
        JsonObject metadata;
        try
        {
            metadata = JsonNode.Parse(string.IsNullOrWhiteSpace(document.Metadata) ? "{}" : document.Metadata) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            metadata = new JsonObject();
        }
        foreach (var (key, value) in outcome.Metadata)
        {
            metadata[key] = value is null ? null : JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web);
        }
        document.Metadata = metadata.ToJsonString();

        var locked = document.LockedFields.ToHashSet(StringComparer.Ordinal);
        // E-Mail-Betreff ist ein verlässlicher Titel; PDF-Titel aus Metadaten sind oft Programmnamen und werden ignoriert.
        if (document.Format is FileFormat.Eml or FileFormat.Msg && !string.IsNullOrWhiteSpace(outcome.Title) && !locked.Contains(FieldKeys.Title)
            && document.Title == DocumentLifecycle.TitleFromFileName(document.OriginalFileName))
        {
            document.Title = TextNormalizer.Truncate(outcome.Title.Trim(), 300);
        }
        if (document.DocumentDate is null && !locked.Contains(FieldKeys.DocumentDate))
        {
            var firstPages = string.Join("\n", outcome.Pages.Take(2).Select(p => p.Text));
            var (date, _, ambiguous) = GermanDateParser.FindInvoiceDate(firstPages);
            if (date is { } found && !ambiguous) document.DocumentDate = found;
            else if (document.Format is FileFormat.Eml or FileFormat.Msg && outcome.CreatedAt is { } sent) document.DocumentDate = DateOnly.FromDateTime(sent.LocalDateTime);
        }
    }

    private static async Task SaveQuietlyAsync(DmsDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception)
        {
            // Der eigentliche Fehler wird vom Job-Executor protokolliert.
        }
    }

    private sealed class ExtractOutcome(string engine, string? engineVersion)
    {
        public string Engine { get; } = engine;
        public string? EngineVersion { get; } = engineVersion;
        public List<ExtractedPage> Pages { get; } = [];
        public List<string> Notes { get; } = [];
        public Dictionary<string, object?> Metadata { get; set; } = new(StringComparer.Ordinal);
        public string? Title { get; init; }
        public DateTimeOffset? CreatedAt { get; set; }
        public StepStatus OcrStep { get; set; } = StepStatus.Skipped;
        public string? OcrEngine { get; set; }
        public string? OcrEngineVersion { get; set; }
        public string? OcrMessage { get; set; }
        public long OcrDurationMs { get; set; }
        public int OcrPages { get; set; }
    }
}
