using System.Text;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Ocr;

/// <summary>Ergebnis eines OCR-Laufs.</summary>
/// <param name="OutputPdf">Durchsuchbares PDF im Arbeitsverzeichnis (falls erzeugt).</param>
/// <param name="OcrPages">Seiten, die per OCR erkannt wurden (1-basiert).</param>
/// <param name="Pages">Direkt gelieferte OCR-Texte (Tesseract-Pfad); null bedeutet: Text aus <paramref name="OutputPdf"/> lesen.</param>
public sealed record OcrResult(
    OcrStatus Status,
    string? OutputPdf,
    IReadOnlyCollection<int> OcrPages,
    IReadOnlyList<ExtractedPage>? Pages,
    string Engine,
    string? EngineVersion,
    string? Message);

/// <summary>
/// OCR-Strategie: OCRmyPDF (erhält Originalseiten, ergänzt eine Textebene, dreht und begradigt Seiten) wird bevorzugt.
/// Ist es nicht installiert oder scheitert es, wird Tesseract direkt verwendet (liefert zusätzlich Wortkonfidenzen).
/// </summary>
public sealed class OcrService(ProcessRunner runner, ToolCatalog toolCatalog, ILoggerFactory loggerFactory)
{
    private static readonly HashSet<string> OcrMyPdfImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".tif", ".tiff" };
    private readonly ILogger _logger = loggerFactory.CreateLogger("Dms.Ocr");
    private readonly ILogger _ocrmypdfLog = loggerFactory.CreateLogger("tool:ocrmypdf");
    private readonly ILogger _tesseractLog = loggerFactory.CreateLogger("tool:tesseract");

    /// <summary>OCR für ein PDF. <paramref name="pagesToOcr"/> leer + <paramref name="forceAll"/> = alle Seiten neu erkennen.</summary>
    public async Task<OcrResult> OcrPdfAsync(string inputPdf, IReadOnlyCollection<int> pagesToOcr, bool anyTargetHasText, int totalPages,
        DmsSettings settings, string workDir, bool forceAll, CancellationToken ct, bool forceTesseract = false)
    {
        var tools = await toolCatalog.GetAsync(ct);
        var languages = ResolveLanguages(settings.Ocr.Languages, tools);
        if (languages is null)
            return new OcrResult(OcrStatus.Failed, null, [], null, "tesseract", null, "Tesseract ist nicht installiert – OCR nicht möglich.");

        if (tools.OcrMyPdf.Available && !forceTesseract)
        {
            var output = Path.Combine(workDir, "ocr.pdf");
            var args = CommonOcrMyPdfArgs(settings, tools, languages, OcrThreads(settings));
            if (forceAll)
            {
                args.Add("--force-ocr");
            }
            else
            {
                args.Add(anyTargetHasText ? "--force-ocr" : "--skip-text");
                if (pagesToOcr.Count < totalPages && tools.OcrMyPdfSupports("--pages"))
                {
                    args.Add("--pages");
                    args.Add(PageRanges(pagesToOcr));
                }
            }
            args.Add(inputPdf);
            args.Add(output);

            var pageCount = forceAll ? Math.Max(totalPages, 1) : Math.Max(pagesToOcr.Count, 1);
            var result = await RunOcrMyPdfAsync(args, workDir, pageCount, settings, ct);
            switch (result.ExitCode)
            {
                case 0 or 10 when File.Exists(output):
                    var ocrPages = forceAll || pagesToOcr.Count == 0 ? Enumerable.Range(1, Math.Max(totalPages, 1)).ToList() : pagesToOcr.ToList();
                    return new OcrResult(OcrStatus.Completed, output, ocrPages, null, "ocrmypdf", tools.OcrMyPdf.Version, null);
                case 6:
                    return new OcrResult(OcrStatus.NotRequired, null, [], null, "ocrmypdf", tools.OcrMyPdf.Version, "Das PDF enthält bereits Text.");
                case 8:
                    throw new DocumentProcessingException("Das PDF ist verschlüsselt – OCR nicht möglich.", DocumentProcessingException.Encrypted);
            }
            _logger.LogWarning("OCRmyPDF ist fehlgeschlagen (Exit-Code {ExitCode}{Timeout}) – Tesseract-Fallback wird verwendet. {Error}",
                result.ExitCode, result.TimedOut ? ", Zeitüberschreitung" : string.Empty, LastLines(result.StandardError, 3));
            if (forceAll && totalPages == 0)
                return new OcrResult(OcrStatus.Failed, null, [], null, "ocrmypdf", tools.OcrMyPdf.Version, $"OCRmyPDF Exit-Code {result.ExitCode}: {LastLines(result.StandardError, 2)}");
        }

        if (!tools.Pdftoppm.Available)
            return new OcrResult(OcrStatus.Failed, null, [], null, "tesseract", tools.Tesseract.Version, "pdftoppm (poppler-utils) fehlt – PDF-Seiten können nicht gerastert werden.");
        var targets = forceAll || pagesToOcr.Count == 0 ? Enumerable.Range(1, Math.Max(totalPages, 1)).ToList() : pagesToOcr.OrderBy(p => p).ToList();
        return await OcrPdfPagesWithTesseractAsync(inputPdf, targets, settings, tools, languages, workDir, ct);
    }

    /// <summary>OCR für Bilddateien: OCRmyPDF (berücksichtigt EXIF-Drehung, Ausrichtung, Schräglage), sonst Tesseract.</summary>
    public async Task<OcrResult> OcrImageAsync(string inputImage, DmsSettings settings, string workDir, CancellationToken ct, bool forceTesseract = false)
    {
        var tools = await toolCatalog.GetAsync(ct);
        var languages = ResolveLanguages(settings.Ocr.Languages, tools);
        if (languages is null)
            return new OcrResult(OcrStatus.Failed, null, [], null, "tesseract", null, "Tesseract ist nicht installiert – OCR nicht möglich.");

        if (tools.OcrMyPdf.Available && !forceTesseract && OcrMyPdfImageExtensions.Contains(Path.GetExtension(inputImage)))
        {
            var output = Path.Combine(workDir, "ocr.pdf");
            var args = CommonOcrMyPdfArgs(settings, tools, languages, OcrThreads(settings));
            var result = await RunOcrMyPdfAsync([.. args, inputImage, output], workDir, 1, settings, ct);
            if (result.ExitCode != 0 && (result.StandardError.Contains("image-dpi", StringComparison.OrdinalIgnoreCase) ||
                                         result.StandardError.Contains("resolution", StringComparison.OrdinalIgnoreCase)))
            {
                // Fotos haben oft keine oder eine unglaubwürdige DPI-Angabe – 300 DPI ist für Belege eine gute Annahme.
                result = await RunOcrMyPdfAsync([.. args, "--image-dpi", "300", inputImage, output], workDir, 1, settings, ct);
            }
            if (result.ExitCode is 0 or 10 && File.Exists(output))
                return new OcrResult(OcrStatus.Completed, output, [], null, "ocrmypdf", tools.OcrMyPdf.Version, null);
            _logger.LogWarning("OCRmyPDF konnte das Bild nicht verarbeiten (Exit-Code {ExitCode}) – Tesseract-Fallback. {Error}", result.ExitCode, LastLines(result.StandardError, 3));
        }

        var outputBase = Path.Combine(workDir, "tesseract-ocr");
        var tesseractArgs = new List<string> { inputImage, outputBase, "-l", languages, "--psm", tools.HasOsd ? "1" : "3", "pdf", "tsv" };
        var run = await RunTesseractAsync(tesseractArgs, TimeSpan.FromSeconds(Math.Max(settings.Ocr.PageTimeoutSeconds, 30) * 2), settings, ct);
        if (!run.Success || !File.Exists(outputBase + ".tsv"))
            return new OcrResult(OcrStatus.Failed, null, [], null, "tesseract", tools.Tesseract.Version,
                run.TimedOut ? "Zeitüberschreitung bei der Texterkennung." : $"Tesseract-Fehler: {LastLines(run.StandardError, 2)}");

        var pages = TesseractTsv.Parse(await File.ReadAllTextAsync(outputBase + ".tsv", ct))
            .Select(p => new ExtractedPage(p.PageNumber, p.Text, PageTextSource.Ocr, p.Confidence)).ToList();
        if (pages.Count == 0) pages.Add(new ExtractedPage(1, string.Empty, PageTextSource.Ocr));
        if (settings.Ocr.Deskew && NeedsRetry(pages[0]))
            pages[0] = await RetryPageAsync(inputImage, pages[0], languages, workDir, settings, ct);
        var pdf = File.Exists(outputBase + ".pdf") ? outputBase + ".pdf" : null;
        return new OcrResult(OcrStatus.Completed, pdf, pages.Select(p => p.PageNumber).ToList(), pages, "tesseract", tools.Tesseract.Version, null);
    }

    private async Task<OcrResult> OcrPdfPagesWithTesseractAsync(string inputPdf, IReadOnlyList<int> pages, DmsSettings settings, ToolSet tools,
        string languages, string workDir, CancellationToken ct)
    {
        var results = new List<ExtractedPage>();
        var failures = 0;
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            var prefix = Path.Combine(workDir, $"page-{page:D5}");
            var render = await runner.RunAsync("pdftoppm",
                ["-r", "300", "-f", page.ToString(), "-l", page.ToString(), "-png", "-singlefile", inputPdf, prefix],
                TimeSpan.FromSeconds(Math.Max(settings.Ocr.PageTimeoutSeconds, 30)), ct);
            if (!render.Success || !File.Exists(prefix + ".png"))
            {
                failures++;
                continue;
            }
            if (ExceedsImageLimit(prefix + ".png", settings))
            {
                _logger.LogWarning("OCR-Seite {Page} überschreitet das eingestellte Größenlimit.", page);
                failures++;
                continue;
            }
            var run = await RunTesseractAsync([prefix + ".png", "stdout", "-l", languages, "--psm", tools.HasOsd ? "1" : "3", "tsv"],
                TimeSpan.FromSeconds(Math.Max(settings.Ocr.PageTimeoutSeconds, 30)), settings, ct);
            if (!run.Success)
            {
                failures++;
                continue;
            }
            var parsed = TesseractTsv.Parse(run.StandardOutput).FirstOrDefault();
            var extracted = new ExtractedPage(page, parsed?.Text ?? string.Empty, PageTextSource.Ocr, parsed?.Confidence);
            if (settings.Ocr.Deskew && NeedsRetry(extracted))
                extracted = await RetryPageAsync(prefix + ".png", extracted, languages, workDir, settings, ct);
            results.Add(extracted);
            File.Delete(prefix + ".png");
        }
        var status = failures == 0 ? OcrStatus.Completed : results.Count > 0 ? OcrStatus.Partial : OcrStatus.Failed;
        var message = failures > 0 ? $"{failures} von {pages.Count} Seiten konnten nicht erkannt werden." : null;
        return new OcrResult(status, null, results.Select(r => r.PageNumber).ToList(), results, "tesseract", tools.Tesseract.Version, message);
    }

    internal static bool NeedsRetry(ExtractedPage page) =>
        TextQualityAnalyzer.Analyze(page.Text).Quality <= TextQuality.Poor || page.OcrConfidence is < 50;

    internal static bool IsBetterRetry(ExtractedPage candidate, ExtractedPage current)
    {
        var a = TextQualityAnalyzer.Analyze(candidate.Text);
        var b = TextQualityAnalyzer.Analyze(current.Text);
        if (a.Quality < b.Quality || a.AlphaNumeric == 0) return false;
        if (b.AlphaNumeric > 0 && (current.OcrConfidence is null or >= 50) && candidate.OcrConfidence is < 50) return false;
        if (a.Quality > b.Quality) return true;
        if (candidate.OcrConfidence is { } ac && current.OcrConfidence is { } bc)
            return (a.AlphaNumeric > b.AlphaNumeric * 1.2 && ac >= bc - 5)
                   || (a.AlphaNumeric >= b.AlphaNumeric * 0.8 && ac >= bc + 10);
        return a.AlphaNumeric > b.AlphaNumeric * 1.2;
    }

    private async Task<ExtractedPage> RetryPageAsync(string image, ExtractedPage current, string languages, string workDir,
        DmsSettings settings, CancellationToken ct)
    {
        if (ExceedsImageLimit(image, settings))
        {
            _logger.LogWarning("OCR-Nachbearbeitung überschreitet das eingestellte Größenlimit.");
            return current;
        }
        var script = Path.Combine(workDir, "deskew.py");
        var corrected = Path.Combine(workDir, $"deskew-{current.PageNumber:D5}.png");
        File.Delete(corrected);
        await using (var resource = typeof(OcrService).Assembly.GetManifestResourceStream("Dms.Infrastructure.Ocr.Deskew.py")
            ?? throw new InvalidOperationException("Das Skript zur OCR-Schräglagenkorrektur fehlt."))
        await using (var output = File.Create(script))
            await resource.CopyToAsync(output, ct);

        try
        {
            var deskew = await runner.RunAsync("python3",
                [script, image, corrected, settings.Ocr.SkipBigMegapixels.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                TimeSpan.FromSeconds(Math.Max(settings.Ocr.PageTimeoutSeconds, 30)), ct, workDir);
            if (!deskew.Success)
            {
                _logger.LogWarning("OCR-Schräglagenkorrektur fehlgeschlagen: {Error}", LastLines(deskew.StandardError, 2));
                File.Delete(corrected);
                if (deskew.ExitCode == 2) return current;
            }
            else
                _logger.LogInformation("OCR-Schräglagenkorrektur: {Message}", deskew.StandardOutput.Trim());
        }
        catch (ToolNotAvailableException ex)
        {
            _logger.LogWarning("{Message} OCR wird ohne Schräglagenkorrektur wiederholt.", ex.Message);
        }

        var retryImage = File.Exists(corrected) ? corrected : image;
        var modes = retryImage == corrected ? new[] { "3", "11" } : ["11"];
        foreach (var mode in modes)
        {
            var retry = await RunTesseractAsync([retryImage, "stdout", "-l", languages, "--psm", mode, "tsv"],
                TimeSpan.FromSeconds(Math.Max(settings.Ocr.PageTimeoutSeconds, 30)), settings, ct);
            if (!retry.Success)
            {
                _logger.LogWarning("Wiederholte OCR fehlgeschlagen: {Error}", LastLines(retry.StandardError, 2));
                continue;
            }
            var parsed = TesseractTsv.Parse(retry.StandardOutput).FirstOrDefault();
            var candidate = new ExtractedPage(current.PageNumber, parsed?.Text ?? string.Empty, PageTextSource.Ocr, parsed?.Confidence);
            if (IsBetterRetry(candidate, current)) current = candidate;
            if (!NeedsRetry(current)) break;
        }
        if (File.Exists(corrected)) File.Delete(corrected);
        return current;
    }

    private static bool ExceedsImageLimit(string image, DmsSettings settings) =>
        settings.Ocr.SkipBigMegapixels > 0 && ImageInfo.TryGetSize(image) is { } size
        && (long)size.Width * size.Height > (long)settings.Ocr.SkipBigMegapixels * 1_000_000;

    private List<string> CommonOcrMyPdfArgs(DmsSettings settings, ToolSet tools, string languages, int threads)
    {
        var args = new List<string> { "-l", languages, "--output-type", "pdf", "--jobs", threads.ToString() };
        if (settings.Ocr.RotatePages && tools.HasOsd) args.Add("--rotate-pages");
        if (settings.Ocr.Deskew) args.Add("--deskew");
        if (tools.OcrMyPdfSupports("--tesseract-timeout"))
        {
            args.Add("--tesseract-timeout");
            args.Add(Math.Max(settings.Ocr.PageTimeoutSeconds, 10).ToString());
        }
        if (settings.Ocr.SkipBigMegapixels > 0 && tools.OcrMyPdfSupports("--skip-big"))
        {
            args.Add("--skip-big");
            args.Add(settings.Ocr.SkipBigMegapixels.ToString());
        }
        // Das Original bleibt unverändert erhalten; nur die abgeleitete OCR-Kopie verliert eine eventuelle Signatur.
        if (tools.OcrMyPdfSupports("--invalidate-digital-signatures")) args.Add("--invalidate-digital-signatures");
        return args;
    }

    private async Task<ProcessResult> RunOcrMyPdfAsync(List<string> args, string workDir, int pages, DmsSettings settings, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(settings.Ocr.TimeoutSeconds, pages * 30));
        var environment = new Dictionary<string, string> { ["TMPDIR"] = workDir, ["OMP_THREAD_LIMIT"] = "1" };
        _ocrmypdfLog.LogInformation("ocrmypdf {Arguments}", string.Join(' ', args.Select(Path.GetFileName)));
        var result = await runner.RunAsync("ocrmypdf", args, timeout, ct, workDir, environment, line =>
        {
            if (!string.IsNullOrWhiteSpace(line)) _ocrmypdfLog.LogInformation("{Line}", line.Trim());
        });
        return result;
    }

    private async Task<ProcessResult> RunTesseractAsync(List<string> args, TimeSpan timeout, DmsSettings settings, CancellationToken ct)
    {
        var threads = Math.Max(1, settings.Ocr.ThreadsPerJob > 0 ? settings.Ocr.ThreadsPerJob : 1);
        _tesseractLog.LogInformation("tesseract {Arguments}", string.Join(' ', args.Select(a => a.Contains('/') ? Path.GetFileName(a) : a)));
        return await runner.RunAsync("tesseract", args, timeout, ct, environment: new Dictionary<string, string> { ["OMP_THREAD_LIMIT"] = threads.ToString() },
            onStandardError: line =>
            {
                if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith("Estimating resolution", StringComparison.Ordinal))
                    _tesseractLog.LogDebug("{Line}", line.Trim());
            });
    }

    public static int OcrThreads(DmsSettings settings) =>
        settings.Ocr.ThreadsPerJob > 0
            ? settings.Ocr.ThreadsPerJob
            : Math.Clamp(Environment.ProcessorCount / Math.Max(1, settings.Processing.OcrConcurrency), 1, 8);

    /// <summary>Verwendet nur installierte Sprachen; fällt auf Englisch zurück. null = Tesseract fehlt.</summary>
    public string? ResolveLanguages(string configured, ToolSet tools)
    {
        if (!tools.Tesseract.Available) return null;
        var installed = tools.TesseractLanguages;
        var wanted = configured.Split(['+', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var usable = wanted.Where(l => installed.Count == 0 || installed.Contains(l)).ToList();
        var missing = wanted.Except(usable).ToList();
        if (missing.Count > 0)
            _logger.LogWarning("OCR-Sprachpakete fehlen: {Missing}. Installiert: {Installed}", string.Join(", ", missing), string.Join(", ", installed));
        if (usable.Count == 0) usable.Add(installed.Contains("eng") || installed.Count == 0 ? "eng" : installed.First(l => l != "osd"));
        return string.Join('+', usable);
    }

    /// <summary>Kompakte Seitenliste für --pages, z. B. "1,3-5,9".</summary>
    public static string PageRanges(IEnumerable<int> pages)
    {
        var sorted = pages.Distinct().OrderBy(p => p).ToList();
        var builder = new StringBuilder();
        for (var i = 0; i < sorted.Count; i++)
        {
            var start = sorted[i];
            while (i + 1 < sorted.Count && sorted[i + 1] == sorted[i] + 1) i++;
            if (builder.Length > 0) builder.Append(',');
            builder.Append(start == sorted[i] ? $"{start}" : $"{start}-{sorted[i]}");
        }
        return builder.ToString();
    }

    private static string LastLines(string text, int count) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));
}
