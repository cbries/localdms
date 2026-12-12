using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace Dms.Infrastructure.Processing;

/// <summary>Ermittelt die physische Datei eines Dokuments: verwaltete Kopie oder vorhandener Quellspeicherort.</summary>
public sealed class DocumentFiles(FileStore store)
{
    public async Task<string?> ResolveOriginalAsync(DmsDbContext db, Document document, CancellationToken ct)
    {
        if (document.StoragePath is not null && store.Exists(document.StoragePath)) return store.Resolve(document.StoragePath);

        var locations = await db.Locations.AsNoTracking().Include(l => l.Source)
            .Where(l => l.DocumentId == document.Id && l.Status == LocationStatus.Present)
            .OrderByDescending(l => l.LastSeenAt).ToListAsync(ct);
        foreach (var location in locations)
        {
            var path = TryResolveLocation(location.Source, location.RelativePath);
            if (path is null) continue;
            // Eine inzwischen veränderte Datei gehört nicht mehr zu diesem Dokument (der nächste Scan importiert sie neu).
            if (new FileInfo(path).Length != document.SizeBytes) continue;
            return path;
        }
        return null;
    }

    public string? TryResolveLocation(DocumentSource? source, string relativePath)
    {
        if (source is null) return null;
        if (source.Kind == SourceKind.Managed) return null;
        if (!PathGuard.IsWithinAny(store.Options.EffectiveSourceRoots, source.RootPath)) return null;
        try
        {
            var full = PathGuard.ResolveExisting(source.RootPath, relativePath);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>PDF für Anzeige und Vorschaubilder: OCR-Fassung, konvertierte Vorschau oder Original-PDF.</summary>
    public async Task<string?> ResolveViewPdfAsync(DmsDbContext db, Document document, CancellationToken ct)
    {
        if (document.OcrPdfPath is not null && store.Exists(document.OcrPdfPath)) return store.Resolve(document.OcrPdfPath);
        if (document.PreviewPdfPath is not null && store.Exists(document.PreviewPdfPath)) return store.Resolve(document.PreviewPdfPath);
        if (document.Format == FileFormat.Pdf) return await ResolveOriginalAsync(db, document, ct);
        return null;
    }
}
