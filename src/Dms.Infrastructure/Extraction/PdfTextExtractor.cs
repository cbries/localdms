using Dms.Core.Domain;
using Dms.Core.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Dms.Infrastructure.Extraction;

public sealed record PdfPageInfo(int PageNumber, string Text, TextQualityResult Quality, bool HasImages);

/// <summary>Liest die vorhandene Textebene eines PDF seitenweise (PdfPig, Lesereihenfolge des Inhaltsstroms).</summary>
public sealed class PdfTextExtractor : IDocumentExtractor
{
    public const int MaxPages = 5000;

    public bool CanHandle(FileFormat format) => format == FileFormat.Pdf;

    public Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct)
    {
        var result = new ExtractionResult { Engine = "PdfPig", EngineVersion = typeof(PdfDocument).Assembly.GetName().Version?.ToString(3) };
        var pages = ReadPages(path, ct, result);
        foreach (var page in pages)
            result.Pages.Add(new ExtractedPage(page.PageNumber, page.Text, page.Text.Length > 0 ? PageTextSource.Embedded : PageTextSource.None));
        result.RequiresOcr = pages.Count == 0 || pages.Any(p => p.Quality.Quality <= TextQuality.Poor);
        return Task.FromResult(result);
    }

    /// <summary>Liest alle Seiten inkl. Qualitätsbewertung. Wirft <see cref="DocumentProcessingException"/> bei verschlüsselten oder beschädigten Dateien.</summary>
    public static List<PdfPageInfo> ReadPages(string path, CancellationToken ct, ExtractionResult? metadataTarget = null)
    {
        try
        {
            using var document = PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            if (metadataTarget is not null)
            {
                var info = document.Information;
                metadataTarget.Title = string.IsNullOrWhiteSpace(info.Title) ? null : info.Title.Trim();
                metadataTarget.CreatedAt = SafeDate(info.GetCreatedDateTimeOffset);
                Put(metadataTarget, "pdf_author", info.Author);
                Put(metadataTarget, "pdf_creator", info.Creator);
                Put(metadataTarget, "pdf_producer", info.Producer);
                Put(metadataTarget, "pdf_subject", info.Subject);
                Put(metadataTarget, "pdf_version", document.Version.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                if (document.IsEncrypted) metadataTarget.Metadata["pdf_encrypted"] = true;
            }

            var pages = new List<PdfPageInfo>(Math.Min(document.NumberOfPages, MaxPages));
            for (var i = 1; i <= Math.Min(document.NumberOfPages, MaxPages); i++)
            {
                ct.ThrowIfCancellationRequested();
                string text;
                var hasImages = false;
                try
                {
                    var page = document.GetPage(i);
                    text = TextNormalizer.CleanExtractedText(ContentOrderTextExtractor.GetText(page, new ContentOrderTextExtractor.Options
                    {
                        SeparateParagraphsWithDoubleNewline = true,
                        ReplaceWhitespaceWithSpace = true,
                    }));
                    hasImages = page.NumberOfImages > 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not PdfDocumentEncryptedException)
                {
                    // Einzelne defekte Seiten dürfen das Dokument nicht unbrauchbar machen.
                    text = string.Empty;
                    metadataTarget?.Notes.Add($"Seite {i} konnte nicht gelesen werden: {ex.Message}");
                }
                pages.Add(new PdfPageInfo(i, text, TextQualityAnalyzer.Analyze(text), hasImages));
            }
            if (document.NumberOfPages > MaxPages)
                metadataTarget?.Notes.Add($"Nur die ersten {MaxPages} von {document.NumberOfPages} Seiten wurden verarbeitet.");
            return pages;
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new DocumentProcessingException("Das PDF ist passwortgeschützt und kann nicht gelesen werden.", DocumentProcessingException.Encrypted, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DocumentProcessingException)
        {
            throw new DocumentProcessingException($"Das PDF ist beschädigt oder kann nicht gelesen werden: {ex.Message}", DocumentProcessingException.Corrupt, ex);
        }
    }

    public static int CountPages(string path)
    {
        using var document = PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        return document.NumberOfPages;
    }

    private static DateTimeOffset? SafeDate(Func<DateTimeOffset?> getter)
    {
        try
        {
            var value = getter();
            return value is { } v && v.Year is > 1980 and < 2200 ? v.ToUniversalTime() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void Put(ExtractionResult result, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) result.Metadata[key] = value.Trim();
    }
}
