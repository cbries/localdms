using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Dms.Core.Domain;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Settings;

public sealed class SourcesModel(
    SourceManager manager,
    IDbContextFactory<DmsDbContext> dbFactory,
    SettingsService settingsService,
    AuditService audit) : PageModel
{
    public sealed class InputModel
    {
        public Guid? Id { get; set; }

        [Required(ErrorMessage = "Bitte einen Namen angeben."), StringLength(200)]
        public string Name { get; set; } = string.Empty;

        public SourceKind Kind { get; set; } = SourceKind.Reference;

        [Required(ErrorMessage = "Bitte einen Ordner auswählen.")]
        public string RootPath { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;
        public bool Recursive { get; set; } = true;
        public bool WatchChanges { get; set; } = true;

        [Range(0, 10080, ErrorMessage = "0–10.080 Minuten")]
        public int ScanIntervalMinutes { get; set; } = 60;

        public bool KeepManagedCopy { get; set; }
        public InboxAfterImport AfterImport { get; set; } = InboxAfterImport.Keep;

        [StringLength(2000)] public string? IncludePatterns { get; set; }
        [StringLength(2000)] public string? ExcludePatterns { get; set; }

        public SourceInput ToSourceInput() => new(Name, Kind, RootPath, Enabled, Recursive, WatchChanges, ScanIntervalMinutes,
            KeepManagedCopy, AfterImport, IncludePatterns, ExcludePatterns);

        public static InputModel From(DocumentSource s) => new()
        {
            Id = s.Id, Name = s.Name, Kind = s.Kind, RootPath = s.RootPath, Enabled = s.Enabled, Recursive = s.Recursive,
            WatchChanges = s.WatchChanges, ScanIntervalMinutes = s.ScanIntervalMinutes, KeepManagedCopy = s.KeepManagedCopy,
            AfterImport = s.AfterImport, IncludePatterns = s.IncludePatterns, ExcludePatterns = s.ExcludePatterns,
        };
    }

    public sealed record ScanSummary(
        int Files, int New, int Changed, int Unchanged, int Reappeared, int Missing, int Unsupported, int Excluded, int TooLarge, int Empty,
        int Errors, bool Completed, string? Warning, long DurationMs,
        IReadOnlyList<(string Extension, int Count, IReadOnlyList<string> Examples)> UnsupportedExtensions,
        IReadOnlyList<(string Path, string Message)> Issues);

    public sealed record SourceRow(DocumentSource Source, int Documents, int MissingFiles, bool ScanQueued, bool ScanRunning, ScanSummary? Report);

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public IReadOnlyList<SourceRow> Sources { get; private set; } = [];
    public IReadOnlyList<string> AllowedRoots => manager.AllowedRoots;
    public bool ShowEditor { get; private set; }
    public DocumentSource? Editing { get; private set; }
    public DocumentSource? Removing { get; private set; }
    public (int Exclusive, int Shared) RemoveCounts { get; private set; }
    public int DefaultScanInterval { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid? edit, bool create, Guid? remove, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (edit is { } editId)
        {
            Editing = Sources.FirstOrDefault(r => r.Source.Id == editId)?.Source;
            if (Editing is null || Editing.Kind == SourceKind.Managed) return RedirectToPage();
            Input = InputModel.From(Editing);
            ShowEditor = true;
        }
        else if (create)
        {
            Input = new InputModel { ScanIntervalMinutes = DefaultScanInterval };
            ShowEditor = true;
        }
        else if (remove is { } removeId)
        {
            Removing = Sources.FirstOrDefault(r => r.Source.Id == removeId)?.Source;
            if (Removing is null || Removing.IsSystem) return RedirectToPage();
            RemoveCounts = await manager.CountDocumentsAsync(removeId, ct);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid) return await EditorWithErrorAsync(null, ct);

        var isNew = Input.Id is null;
        var result = isNew ? await manager.CreateAsync(Input.ToSourceInput(), ct) : await manager.UpdateAsync(Input.Id!.Value, Input.ToSourceInput(), ct);
        if (!result.Success) return await EditorWithErrorAsync(result.Error, ct);

        await audit.RecordAsync(isNew ? AuditActions.SourceCreated : AuditActions.SourceUpdated, "source", result.Id?.ToString(),
            new { Input.Name, Input.Kind, Input.RootPath, Input.Enabled, Input.WatchChanges, Input.ScanIntervalMinutes }, ct: ct);
        TempData["Success"] = (isNew ? $"Quelle „{Input.Name.Trim()}“ angelegt." : $"Quelle „{Input.Name.Trim()}“ gespeichert.")
            + (result.ScanJobId is not null ? " Der erste Scan wurde gestartet – den Fortschritt zeigt die Verarbeitungsseite." : string.Empty);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostToggleAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var source = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null || source.Kind == SourceKind.Managed) return RedirectToPage();
        var input = InputModel.From(source);
        input.Enabled = !source.Enabled;
        var result = await manager.UpdateAsync(id, input.ToSourceInput(), ct);
        if (!result.Success)
        {
            TempData["Error"] = result.Error;
            return RedirectToPage();
        }
        await audit.RecordAsync(AuditActions.SourceUpdated, "source", id.ToString(), new { source.Name, Enabled = input.Enabled }, ct: ct);
        TempData["Success"] = input.Enabled
            ? $"Quelle „{source.Name}“ aktiviert – sie wird jetzt gescannt und überwacht."
            : $"Quelle „{source.Name}“ deaktiviert. Ihre Dokumente bleiben erhalten und durchsuchbar.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostScanAsync(Guid id, CancellationToken ct)
    {
        var result = await manager.ScanAsync(id, full: true, ct);
        if (!result.Success)
        {
            TempData["Error"] = result.Error;
            return RedirectToPage();
        }
        await audit.RecordAsync(AuditActions.SourceScanned, "source", id.ToString(), new { full = true }, ct: ct);
        TempData["Success"] = "Scan gestartet. Neue und geänderte Dateien werden automatisch importiert.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync(Guid id, CancellationToken ct)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var name = await db.Sources.Where(s => s.Id == id).Select(s => s.Name).FirstOrDefaultAsync(ct);
            var removal = await manager.RemoveAsync(id, ct);
            if (removal is null)
            {
                TempData["Error"] = "Diese Quelle kann nicht entfernt werden.";
                return RedirectToPage();
            }
            await audit.RecordAsync(AuditActions.SourceDeleted, "source", id.ToString(), new { name, removal.TrashedDocuments, removal.KeptDocuments }, ct: ct);
            TempData["Success"] = $"Quelle „{name}“ entfernt. "
                + (removal.TrashedDocuments > 0 ? $"{removal.TrashedDocuments} Dokument(e) liegen im Papierkorb und können wiederhergestellt werden. " : string.Empty)
                + "Die Dateien im Ordner wurden nicht verändert.";
        }
        return RedirectToPage();
    }

    private async Task<IActionResult> EditorWithErrorAsync(string? error, CancellationToken ct)
    {
        await LoadAsync(ct);
        ShowEditor = true;
        if (Input.Id is { } id)
        {
            Editing = Sources.FirstOrDefault(r => r.Source.Id == id)?.Source;
            if (Editing is null) return RedirectToPage();
        }
        if (error is not null) ModelState.AddModelError(string.Empty, error);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        DefaultScanInterval = (await settingsService.GetAsync(ct)).Processing.DefaultScanIntervalMinutes;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sources = await db.Sources.AsNoTracking().OrderByDescending(s => s.IsSystem).ThenBy(s => s.Name).ToListAsync(ct);
        var counts = await db.Locations.AsNoTracking().GroupBy(l => l.SourceId)
            .Select(g => new { g.Key, Documents = g.Select(l => l.DocumentId).Distinct().Count(), Missing = g.Count(l => l.Status == LocationStatus.Missing) })
            .ToDictionaryAsync(x => x.Key, ct);
        var scans = await db.Jobs.AsNoTracking()
            .Where(j => j.Type == JobType.ScanSource && j.SourceId != null && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running))
            .Select(j => new { j.SourceId, j.Status }).ToListAsync(ct);
        Sources = sources.Select(s => new SourceRow(
            s,
            counts.TryGetValue(s.Id, out var c) ? c.Documents : 0,
            counts.TryGetValue(s.Id, out var m) ? m.Missing : 0,
            scans.Any(j => j.SourceId == s.Id && j.Status == JobStatus.Pending),
            scans.Any(j => j.SourceId == s.Id && j.Status == JobStatus.Running),
            ParseReport(s.LastScanReport))).ToList();
    }

    internal static ScanSummary? ParseReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            int Int(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
            var unsupported = new List<(string, int, IReadOnlyList<string>)>();
            if (root.TryGetProperty("unsupportedExtensions", out var ext) && ext.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in ext.EnumerateObject())
                {
                    var count = entry.Value.TryGetProperty("count", out var cv) && cv.TryGetInt32(out var ci) ? ci : 0;
                    var examples = entry.Value.TryGetProperty("examples", out var ev) && ev.ValueKind == JsonValueKind.Array
                        ? ev.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToList()
                        : [];
                    unsupported.Add((entry.Name, count, examples));
                }
            }
            var issues = new List<(string, string)>();
            if (root.TryGetProperty("issues", out var iss) && iss.ValueKind == JsonValueKind.Array)
            {
                foreach (var issue in iss.EnumerateArray())
                {
                    issues.Add((issue.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty,
                        issue.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty));
                }
            }
            return new ScanSummary(Int("files"), Int("new"), Int("changed"), Int("unchanged"), Int("reappeared"), Int("missing"),
                Int("unsupported"), Int("excluded"), Int("tooLarge"), Int("empty"), Int("errors"),
                root.TryGetProperty("completed", out var completed) && completed.ValueKind == JsonValueKind.True,
                root.TryGetProperty("warning", out var warning) && warning.ValueKind == JsonValueKind.String ? warning.GetString() : null,
                root.TryGetProperty("durationMs", out var duration) && duration.TryGetInt64(out var ms) ? ms : 0,
                unsupported.OrderByDescending(u => u.Item2).ToList(), issues);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
