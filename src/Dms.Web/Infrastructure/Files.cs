using System.Net.Mime;
using Dms.Core.Domain;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Dms.Web.Infrastructure;

public enum DocumentFileKind { Original, View, Ocr, Preview }

/// <summary>Liefert Originale, PDF-Fassungen und Vorschaubilder sicher aus (Range-Requests, keine aktiven Inhalte inline).</summary>
public sealed class FileResponder(IDbContextFactory<DmsDbContext> dbFactory, DocumentFiles files, FileStore store, AuditService audit)
{
    private static readonly HashSet<string> InlineSafeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf", "image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp", "image/tiff",
    };

    public async Task<IResult> DocumentFileAsync(HttpContext http, Guid id, DocumentFileKind kind, bool download, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (document is null) return Results.NotFound();

        string? path;
        string contentType;
        string fileName;
        switch (kind)
        {
            case DocumentFileKind.Original:
                path = await files.ResolveOriginalAsync(db, document, ct);
                contentType = document.MimeType;
                fileName = document.OriginalFileName;
                break;
            case DocumentFileKind.Ocr:
                path = document.OcrPdfPath is not null && store.Exists(document.OcrPdfPath) ? store.Resolve(document.OcrPdfPath) : null;
                contentType = "application/pdf";
                fileName = Path.GetFileNameWithoutExtension(document.OriginalFileName) + " (durchsuchbar).pdf";
                break;
            case DocumentFileKind.Preview:
                path = document.PreviewPdfPath is not null && store.Exists(document.PreviewPdfPath) ? store.Resolve(document.PreviewPdfPath) : null;
                contentType = "application/pdf";
                fileName = Path.GetFileNameWithoutExtension(document.OriginalFileName) + " (PDF).pdf";
                break;
            default:
                path = await files.ResolveViewPdfAsync(db, document, ct);
                contentType = "application/pdf";
                fileName = Path.ChangeExtension(document.OriginalFileName, ".pdf");
                break;
        }

        if (path is null || !File.Exists(path))
            return Results.Problem("Die Datei ist derzeit nicht verfügbar (Quelle offline oder Datei verschoben).", statusCode: StatusCodes.Status404NotFound);

        var inline = !download && InlineSafeTypes.Contains(contentType);
        if (!inline)
        {
            // Aktive Inhalte (HTML, SVG, XML …) niemals im Kontext der Anwendung ausführen.
            http.Response.Headers[HeaderNames.ContentSecurityPolicy] = "sandbox";
        }
        if (download)
            await audit.RecordAsync(AuditActions.DocumentDownloaded, "document", id.ToString(), new { kind = kind.ToString().ToLowerInvariant(), fileName }, ct: ct);

        http.Response.Headers[HeaderNames.CacheControl] = "private, max-age=300";
        var lastModified = File.GetLastWriteTimeUtc(path);
        return Results.File(path, string.IsNullOrWhiteSpace(contentType) ? MediaTypeNames.Application.Octet : contentType, inline ? null : fileName,
            lastModified: new DateTimeOffset(lastModified, TimeSpan.Zero), enableRangeProcessing: true)
            .WithInlineName(http, inline, fileName);
    }

    public async Task<IResult> ThumbnailAsync(HttpContext http, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var thumbnail = await db.Documents.AsNoTracking().Where(d => d.Id == id).Select(d => d.ThumbnailPath).FirstOrDefaultAsync(ct);
        if (thumbnail is null || !store.Exists(thumbnail)) return Results.NotFound();
        var path = store.Resolve(thumbnail);
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg",
        };
        http.Response.Headers[HeaderNames.CacheControl] = "private, max-age=86400";
        return Results.File(path, type, lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero));
    }
}

internal static class ResultExtensions
{
    /// <summary>Setzt bei Inline-Auslieferung einen Dateinamen, damit „Speichern unter“ im Browser sinnvoll vorbelegt ist.</summary>
    public static IResult WithInlineName(this IResult result, HttpContext http, bool inline, string fileName)
    {
        if (inline)
        {
            var disposition = new ContentDispositionHeaderValue("inline");
            disposition.SetHttpFileName(fileName);
            http.Response.Headers[HeaderNames.ContentDisposition] = disposition.ToString();
        }
        return result;
    }
}

public sealed record UploadResult(string FileName, string Outcome, Guid? DocumentId, string Message, bool Success);

/// <summary>Nimmt Uploads per Multipart-Streaming entgegen (keine Pufferung im Speicher) und übergibt sie dem Import.</summary>
public sealed class UploadService(DocumentImporter importer, SettingsService settingsService, IOptions<StorageOptions> storage, AuditService audit, ILogger<UploadService> logger)
{
    public const int MaxFilesPerRequest = 200;

    public async Task<IReadOnlyList<UploadResult>> ReceiveAsync(HttpRequest request, Guid? userId, CancellationToken ct)
    {
        var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(request.ContentType).Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary)) throw new InvalidDataException("Ungültiger Upload (Multipart-Grenze fehlt).");

        var settings = await settingsService.GetAsync(ct);
        var maxBytes = (long)Math.Max(1, settings.Processing.MaxFileSizeMb) * 1024 * 1024;
        var tempRoot = storage.Value.Temp;
        Directory.CreateDirectory(tempRoot);

        var results = new List<UploadResult>();
        var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = null };
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || !disposition.IsFileDisposition()) continue;
            if (results.Count >= MaxFilesPerRequest)
            {
                results.Add(new UploadResult("…", "Rejected", null, $"Höchstens {MaxFilesPerRequest} Dateien pro Upload.", false));
                break;
            }

            var fileName = Path.GetFileName((disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : disposition.FileName.Value ?? "upload").Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "upload";
            var temp = Path.Combine(tempRoot, $"upload-{Guid.CreateVersion7():N}{Path.GetExtension(fileName)}");
            var tooLarge = false;
            try
            {
                await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await section.Body.ReadAsync(buffer, ct)) > 0)
                    {
                        total += read;
                        if (total > maxBytes)
                        {
                            tooLarge = true;
                            break;
                        }
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                }

                if (tooLarge)
                {
                    await section.Body.DrainAsync(ct);
                    results.Add(new UploadResult(fileName, "Rejected", null, $"Die Datei ist größer als {settings.Processing.MaxFileSizeMb} MB.", false));
                    continue;
                }

                var outcome = await importer.ImportUploadAsync(temp, fileName, userId, ct);
                var success = outcome.Kind is not (ImportOutcomeKind.Rejected or ImportOutcomeKind.Skipped);
                results.Add(new UploadResult(fileName, outcome.Kind.ToString(), outcome.DocumentId, outcome.Message, success));
                if (success && outcome.DocumentId is { } documentId)
                    await audit.RecordAsync(AuditActions.DocumentUploaded, "document", documentId.ToString(), new { fileName, outcome = outcome.Kind.ToString() }, ct: ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Upload von {FileName} fehlgeschlagen.", fileName);
                results.Add(new UploadResult(fileName, "Rejected", null, "Die Datei konnte nicht gespeichert werden: " + ex.Message, false));
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        return results;
    }

    public static string OutcomeLabel(string outcome) => outcome switch
    {
        nameof(ImportOutcomeKind.Imported) => "Importiert",
        nameof(ImportOutcomeKind.Duplicate) => "Bereits vorhanden",
        nameof(ImportOutcomeKind.Unchanged) => "Unverändert",
        nameof(ImportOutcomeKind.NewVersion) => "Neue Version",
        nameof(ImportOutcomeKind.Restored) => "Wiederhergestellt",
        nameof(ImportOutcomeKind.Moved) => "Verschoben",
        nameof(ImportOutcomeKind.Skipped) => "Übersprungen",
        _ => "Abgelehnt",
    };
}
