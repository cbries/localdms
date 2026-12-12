namespace Dms.Infrastructure.Monitoring;

public sealed record MountEntry(string Device, string MountPoint, string FileSystem, bool ReadOnly)
{
    private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "fuse.sshfs", "sshfs", "9p", "fuse.rclone", "davfs", "fuse.davfs2", "afs", "glusterfs", "ceph",
    };

    /// <summary>Netzwerkdateisysteme melden Änderungen oft unzuverlässig – dort zählen die regelmäßigen Scans.</summary>
    public bool IsNetwork => NetworkFileSystems.Contains(FileSystem) || FileSystem.StartsWith("nfs", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Liest die Einhängepunkte aus <c>/proc/self/mounts</c> und ordnet Pfade ihrem Dateisystem zu (nur Linux).</summary>
public static class MountTable
{
    public static IReadOnlyList<MountEntry> Read()
    {
        try
        {
            return File.Exists("/proc/self/mounts") ? Parse(File.ReadAllText("/proc/self/mounts")) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static IReadOnlyList<MountEntry> Parse(string content)
    {
        var result = new List<MountEntry>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length < 4) continue;
            var options = parts[3].Split(',');
            result.Add(new MountEntry(Unescape(parts[0]), Unescape(parts[1]), parts[2], options.Contains("ro")));
        }
        return result;
    }

    /// <summary>Liefert den Einhängepunkt mit dem längsten passenden Präfix (bei mehrfach eingehängten Pfaden den zuletzt eingehängten).</summary>
    public static MountEntry? Find(IReadOnlyList<MountEntry> mounts, string path)
    {
        var full = path.Length > 1 ? path.TrimEnd('/') : path;
        MountEntry? best = null;
        foreach (var mount in mounts)
        {
            var point = mount.MountPoint;
            var matches = point == "/" || full == point || full.StartsWith(point + "/", StringComparison.Ordinal);
            if (matches && (best is null || point.Length >= best.MountPoint.Length)) best = mount;
        }
        return best;
    }

    /// <summary>Die Kernel-Ausgabe kodiert Leerzeichen, Tabs, Zeilenumbrüche und Backslashes oktal (z. B. <c>\040</c>).</summary>
    internal static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var builder = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 3 < value.Length && IsOctal(value[i + 1]) && IsOctal(value[i + 2]) && IsOctal(value[i + 3]))
            {
                builder.Append((char)((value[i + 1] - '0') * 64 + (value[i + 2] - '0') * 8 + (value[i + 3] - '0')));
                i += 3;
            }
            else builder.Append(value[i]);
        }
        return builder.ToString();
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';
}
