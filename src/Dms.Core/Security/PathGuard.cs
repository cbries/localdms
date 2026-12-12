namespace Dms.Core.Security;

/// <summary>
/// Schutz vor Path Traversal und Symlink-Ausbrüchen. Alle Dateizugriffe auf Quellen und den Datenspeicher
/// laufen über diese Prüfungen.
/// </summary>
public static class PathGuard
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string NormalizeRoot(string root)
    {
        var full = Path.GetFullPath(root);
        return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>Liegt <paramref name="path"/> innerhalb von <paramref name="root"/> (oder ist identisch)?</summary>
    public static bool IsWithin(string root, string path)
    {
        var normalizedRoot = NormalizeRoot(root);
        var full = Path.GetFullPath(path);
        if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), normalizedRoot, Comparison)) return true;
        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, Comparison);
    }

    public static bool IsWithinAny(IEnumerable<string> roots, string path) => roots.Any(r => !string.IsNullOrWhiteSpace(r) && IsWithin(r, path));

    /// <summary>
    /// Kombiniert Wurzel und relativen Pfad und stellt sicher, dass das Ergebnis innerhalb der Wurzel bleibt.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">bei Ausbruchsversuchen (../, absolute Pfade).</exception>
    public static string Resolve(string root, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return NormalizeRoot(root);
        if (relativePath.Contains('\0')) throw new UnauthorizedAccessException("Ungültiger Pfad.");
        var relative = relativePath.Replace('\\', '/').TrimStart('/');
        var combined = Path.GetFullPath(Path.Combine(NormalizeRoot(root), relative));
        if (!IsWithin(root, combined)) throw new UnauthorizedAccessException("Der Pfad liegt außerhalb des erlaubten Bereichs.");
        return combined;
    }

    /// <summary>Relativer Pfad mit '/' als Trenner (plattformunabhängig gespeichert).</summary>
    public static string ToRelative(string root, string fullPath)
    {
        if (!IsWithin(root, fullPath)) throw new UnauthorizedAccessException("Der Pfad liegt außerhalb des erlaubten Bereichs.");
        return Path.GetRelativePath(NormalizeRoot(root), Path.GetFullPath(fullPath)).Replace('\\', '/');
    }

    /// <summary>
    /// Prüft, ob der Pfad selbst oder ein Verzeichnis zwischen Wurzel und Ziel ein symbolischer Link ist.
    /// Symlinks werden nicht verfolgt, damit keine Dateien außerhalb der freigegebenen Bereiche gelesen werden.
    /// </summary>
    public static bool ContainsSymlink(string root, string fullPath)
    {
        var normalizedRoot = NormalizeRoot(root);
        var current = Path.GetFullPath(fullPath);
        while (current.Length > normalizedRoot.Length)
        {
            var info = new FileInfo(current);
            if (info.Exists || Directory.Exists(current))
            {
                FileSystemInfo fsi = info.Exists ? info : new DirectoryInfo(current);
                if (fsi.LinkTarget is not null || fsi.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            }
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current) break;
            current = parent;
        }
        return false;
    }

    /// <summary>Löst den Pfad auf und lehnt Symlinks ab.</summary>
    public static string ResolveExisting(string root, string relativePath)
    {
        var full = Resolve(root, relativePath);
        if (ContainsSymlink(root, full)) throw new UnauthorizedAccessException("Symbolische Links werden aus Sicherheitsgründen nicht verfolgt.");
        return full;
    }

    /// <summary>Temporäre Office-Sperrdateien, versteckte Systemdateien u. Ä. werden beim Scan ignoriert.</summary>
    public static bool IsIgnoredFileName(string fileName) =>
        fileName.StartsWith("~$", StringComparison.Ordinal) ||
        fileName.StartsWith(".~lock", StringComparison.Ordinal) ||
        fileName.StartsWith("._", StringComparison.Ordinal) ||
        fileName is ".DS_Store" or "Thumbs.db" or "desktop.ini" ||
        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase);

    public static bool IsIgnoredDirectoryName(string name) =>
        name.StartsWith('.') || name is "@eaDir" or "#recycle" or "$RECYCLE.BIN" or "System Volume Information" or "lost+found" or "node_modules";
}
