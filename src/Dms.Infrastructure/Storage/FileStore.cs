using System.Security.Cryptography;
using Dms.Core.Security;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dms.Infrastructure.Storage;

/// <summary>
/// Verwalteter Dateispeicher. Gespeicherte Pfade beginnen mit einem Bereichsnamen (z. B. <c>originals/ab/abcd….pdf</c>),
/// damit jeder Bereich unabhängig verschoben werden kann. Originale werden inhaltsadressiert abgelegt und nie überschrieben.
/// </summary>
public sealed class FileStore(IOptions<StorageOptions> options, ILogger<FileStore> logger)
{
    public const string OriginalsArea = "originals";
    public const string DerivedArea = "derived";
    public const string ThumbnailsArea = "thumbnails";
    public const string ProcessedArea = "processed";
    public const string QuarantineArea = "quarantine";
    public const string ExportsArea = "exports";

    public StorageOptions Options => options.Value;

    public void EnsureDirectories()
    {
        foreach (var dir in Options.AllDirectories())
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Verzeichnis {Directory} konnte nicht angelegt werden: {Message}", dir, ex.Message);
            }
        }
    }

    public string AreaRoot(string area) => area switch
    {
        OriginalsArea => Options.Originals,
        DerivedArea => Options.Derived,
        ThumbnailsArea => Options.Thumbnails,
        ProcessedArea => Options.Processed,
        QuarantineArea => Options.Quarantine,
        ExportsArea => Options.Exports,
        _ => throw new UnauthorizedAccessException($"Unbekannter Speicherbereich '{area}'."),
    };

    /// <summary>Wandelt einen gespeicherten Bereichspfad in einen absoluten, geprüften Pfad um.</summary>
    public string Resolve(string storedPath)
    {
        var normalized = storedPath.Replace('\\', '/').TrimStart('/');
        var slash = normalized.IndexOf('/');
        if (slash <= 0) throw new UnauthorizedAccessException("Ungültiger Speicherpfad.");
        var area = normalized[..slash];
        return PathGuard.Resolve(AreaRoot(area), normalized[(slash + 1)..]);
    }

    public bool Exists(string? storedPath)
    {
        if (string.IsNullOrEmpty(storedPath)) return false;
        try
        {
            return File.Exists(Resolve(storedPath));
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async Task<(string Sha256, long Size)> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return (Convert.ToHexStringLower(hash), stream.Length);
    }

    public static string OriginalStoredPath(string sha256, string extension) =>
        $"{OriginalsArea}/{sha256[..2]}/{sha256}{NormalizeExtension(extension)}";

    /// <summary>Kopiert eine Datei inhaltsadressiert in den verwalteten Speicher (atomar über eine temporäre Datei).</summary>
    public async Task<string> StoreOriginalAsync(string sourceFile, string sha256, string extension, CancellationToken ct)
    {
        var stored = OriginalStoredPath(sha256, extension);
        var target = Resolve(stored);
        if (File.Exists(target)) return stored;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 128, FileOptions.Asynchronous))
            {
                await source.CopyToAsync(destination, ct);
            }
            var (copiedHash, _) = await HashFileAsync(temp, ct);
            if (!string.Equals(copiedHash, sha256, StringComparison.Ordinal))
                throw new IOException("Die Datei hat sich während des Kopierens verändert (Prüfsumme weicht ab).");
            File.Move(temp, target, overwrite: false);
        }
        catch (IOException) when (File.Exists(target))
        {
            // parallel von einem anderen Vorgang abgelegt
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return stored;
    }

    /// <summary>Übernimmt eine bereits vollständig geschriebene temporäre Datei (Upload) in den verwalteten Speicher.</summary>
    public string AdoptTempFile(string tempFile, string sha256, string extension)
    {
        var stored = OriginalStoredPath(sha256, extension);
        var target = Resolve(stored);
        if (File.Exists(target))
        {
            File.Delete(tempFile);
            return stored;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            File.Move(tempFile, target, overwrite: false);
        }
        catch (IOException)
        {
            // Temp-Verzeichnis auf anderem Dateisystem oder Ziel existiert inzwischen
            if (!File.Exists(target)) File.Copy(tempFile, target, overwrite: false);
            File.Delete(tempFile);
        }
        return stored;
    }

    public static string Shard(Guid id) => id.ToString("N")[^2..];

    public static string DerivedStoredPath(Guid documentId, string fileName) =>
        $"{DerivedArea}/{Shard(documentId)}/{documentId:N}/{fileName}";

    public static string ThumbnailStoredPath(Guid documentId) =>
        $"{ThumbnailsArea}/{Shard(documentId)}/{documentId:N}.png";

    public string EnsureParent(string storedPath)
    {
        var full = Resolve(storedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return full;
    }

    public string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Options.Temp, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string NewTempFilePath(string extension)
    {
        Directory.CreateDirectory(Options.Temp);
        return Path.Combine(Options.Temp, $"upload-{Guid.NewGuid():N}{NormalizeExtension(extension)}");
    }

    public void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Temporäres Verzeichnis {Directory} konnte nicht gelöscht werden: {Message}", directory, ex.Message);
        }
    }

    public void TryDelete(string? storedPath)
    {
        if (string.IsNullOrEmpty(storedPath)) return;
        try
        {
            var full = Resolve(storedPath);
            if (File.Exists(full)) File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Datei {Path} konnte nicht gelöscht werden: {Message}", storedPath, ex.Message);
        }
    }

    /// <summary>Entfernt alle abgeleiteten Dateien eines Dokuments (OCR-PDF, Vorschau-PDF, Vorschaubild).</summary>
    public void DeleteDerived(Guid documentId)
    {
        TryDelete(ThumbnailStoredPath(documentId));
        try
        {
            var dir = Resolve($"{DerivedArea}/{Shard(documentId)}/{documentId:N}");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Abgeleitete Dateien von {DocumentId} konnten nicht gelöscht werden: {Message}", documentId, ex.Message);
        }
    }

    /// <summary>
    /// Verschiebt eine Datei aus dem Eingangsordner nach <c>processed/</c> bzw. <c>quarantine/</c>.
    /// Nur nach ausdrücklicher Konfiguration der Quelle; vorhandene Dateien werden nie überschrieben.
    /// </summary>
    public string MoveIntoArea(string absoluteFile, string area, string relativePath)
    {
        var root = AreaRoot(area);
        var datePrefix = DateTime.UtcNow.ToString("yyyy-MM");
        var target = PathGuard.Resolve(root, Path.Combine(datePrefix, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var candidate = target;
        var counter = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)} ({counter++}){Path.GetExtension(target)}");
        }
        File.Move(absoluteFile, candidate, overwrite: false);
        return $"{area}/{PathGuard.ToRelative(root, candidate)}";
    }

    public static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return string.Empty;
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        ext = ext.ToLowerInvariant();
        return ext.Length > 12 || ext.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.') ? string.Empty : ext;
    }
}
