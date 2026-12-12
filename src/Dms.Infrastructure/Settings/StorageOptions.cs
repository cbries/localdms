namespace Dms.Infrastructure.Settings;

/// <summary>
/// Dateisystempfade (Spezifikation 5.2). Alle Pfade sind einzeln überschreibbar; Standard ist ein Unterordner von <see cref="DataRoot"/>.
/// </summary>
public sealed class StorageOptions
{
    public const string Section = "Storage";

    public string DataRoot { get; set; } = "/data";
    public string? SourcesPath { get; set; }
    public string? InboxPath { get; set; }
    public string? OriginalsPath { get; set; }
    public string? ProcessedPath { get; set; }
    public string? ThumbnailsPath { get; set; }
    public string? DerivedPath { get; set; }
    public string? ExportsPath { get; set; }
    public string? QuarantinePath { get; set; }
    public string? TempPath { get; set; }

    /// <summary>Wurzeln, unterhalb derer Dokumentenquellen angelegt werden dürfen. Standard: Quellen- und Eingangsordner.</summary>
    public List<string> AllowedSourceRoots { get; set; } = [];

    public string Sources => Full(SourcesPath, "sources");
    public string Inbox => Full(InboxPath, "inbox");
    public string Originals => Full(OriginalsPath, "originals");
    public string Processed => Full(ProcessedPath, "processed");
    public string Thumbnails => Full(ThumbnailsPath, "thumbnails");
    public string Derived => Full(DerivedPath, "derived");
    public string Exports => Full(ExportsPath, "exports");
    public string Quarantine => Full(QuarantinePath, "quarantine");
    public string Temp => Full(TempPath, "temp");

    public IReadOnlyList<string> EffectiveSourceRoots =>
        AllowedSourceRoots.Count > 0
            ? AllowedSourceRoots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(Path.GetFullPath).Append(Inbox).Distinct().ToList()
            : [Sources, Inbox];

    /// <summary>Verzeichnisse, deren Inhalte über die Anwendung ausgeliefert werden dürfen (verwaltete Kopien und abgeleitete Dateien).</summary>
    public IReadOnlyList<string> ManagedRoots => [Originals, Processed, Thumbnails, Derived, Exports, Quarantine];

    public IEnumerable<string> AllDirectories() => [Sources, Inbox, Originals, Processed, Thumbnails, Derived, Exports, Quarantine, Temp];

    private string Full(string? configured, string defaultName) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine(DataRoot, defaultName) : configured);
}
