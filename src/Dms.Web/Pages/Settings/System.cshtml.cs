using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Monitoring;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dms.Web.Pages.Settings;

public sealed class SystemModel(
    IDbContextFactory<DmsDbContext> dbFactory,
    IOptions<StorageOptions> storage,
    SettingsService settingsService,
    DocumentCommands commands,
    EmbeddingService embeddings,
    OllamaClient ollama,
    ModelResolver resolver,
    MonitorService monitor,
    AuditService audit,
    IWebHostEnvironment environment,
    TimeProvider time,
    ILogger<SystemModel> logger) : PageModel
{
    public const string BackupStatusFile = "backup-status.json";
    public static readonly TimeSpan BackupWarnAge = TimeSpan.FromDays(7);

    public sealed record AppInfo(string Version, string? Commit, string Runtime, string Os, string Host, string Environment, bool InContainer, DateTimeOffset StartedAt);

    public sealed record DatabaseInfo(string? Version, long SizeBytes, string? VectorVersion, int AppliedMigrations, IReadOnlyList<string> PendingMigrations,
        IReadOnlyList<TableSize> Tables, string? Error);

    public sealed record TableSize(string Name, long Rows, long Bytes);

    public sealed record Counts(int Documents, int Trash, long ArchiveBytes, long Pages, long Chunks, long Embeddings, int Users, int Sources,
        long Jobs, long Events, long AuditEntries);

    public sealed record DirectoryRow(string Key, string Label, string Path, bool Exists, bool Irreplaceable, string Description, MountEntry? Mount,
        long? TotalBytes, long? FreeBytes);

    public sealed record ToolRow(string Name, string Purpose, bool Available, string? Version, string? Hint);

    public sealed record WorkerRow(string WorkerId, string HostName, string Version, bool Online, DateTimeOffset StartedAt, DateTimeOffset HeartbeatAt,
        IReadOnlyList<ToolRow> Tools, IReadOnlyList<string> Languages);

    /// <summary>Inhalt von <c>backup-status.json</c>, geschrieben von <c>scripts/backup.sh</c>.</summary>
    public sealed record BackupStatus(string? Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, double? DurationSeconds, string? Target,
        long? SizeBytes, string? Message, string? Host, bool? IncludesSources, DateTimeOffset? LastSuccessAt = null, bool? Essential = null)
    {
        public bool Succeeded => string.Equals(Status, "success", StringComparison.OrdinalIgnoreCase);
        public bool Running => string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);

        /// <summary>Zeitpunkt der letzten erfolgreichen Sicherung – auch wenn der jüngste Lauf fehlgeschlagen ist oder gerade läuft.</summary>
        public DateTimeOffset? LastSuccess => LastSuccessAt ?? (Succeeded ? FinishedAt : null);
    }

    public sealed record DirectorySize(string Key, long Bytes, long Files, bool Complete);

    public AppInfo App { get; private set; } = default!;
    public DatabaseInfo Database { get; private set; } = default!;
    public Counts Stats { get; private set; } = default!;
    public IReadOnlyList<DirectoryRow> Directories { get; private set; } = [];
    public IReadOnlyList<WorkerRow> Workers { get; private set; } = [];
    public BackupStatus? Backup { get; private set; }
    public IReadOnlyList<(string Name, long Embeddings)> InactiveEmbeddingModels { get; private set; } = [];
    /// <summary>Dokumente, deren Textextraktion noch nicht mit der aktuellen Pipeline-Version geprüft wurde.</summary>
    public int OutdatedExtractions { get; private set; }
    public string? BackupError { get; private set; }
    public string BackupFilePath => Path.Combine(storage.Value.DataRoot, BackupStatusFile);
    public DateTimeOffset Now { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnPostBacklogAsync(CancellationToken ct)
    {
        var reason = await AiBlockerAsync(requireEmbedding: false, ct);
        if (reason is not null)
        {
            TempData["Error"] = reason;
            return RedirectToPage();
        }
        var count = await commands.RequeueAiBacklogAsync(ct);
        await audit.RecordAsync(AuditActions.JobsChanged, "maintenance", "ai-backlog", new { count }, ct: ct);
        TempData["Success"] = count == 0
            ? "Kein KI-Rückstand: Alle Dokumente mit Text sind analysiert oder bereits eingereiht."
            : $"{Ui.Number(count)} Dokument(e) für die KI-Analyse eingereiht. Den Fortschritt sehen Sie unter „Verarbeitung“.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostReclassifyAllAsync(CancellationToken ct)
    {
        var reason = await AiBlockerAsync(requireEmbedding: false, ct, requireAutoClassify: false);
        if (reason is not null)
        {
            TempData["Error"] = reason;
            return RedirectToPage();
        }
        var count = await commands.ReprocessAllAiAsync(ct);
        await audit.RecordAsync(AuditActions.JobsChanged, "maintenance", "ai-reclassify-all", new { count }, ct: ct);
        TempData["Success"] = count == 0
            ? "Es gibt keine Dokumente außerhalb des Papierkorbs."
            : $"{Ui.Number(count)} Dokument(e) für eine erneute KI-Analyse eingeplant. Den Fortschritt sehen Sie unter „Verarbeitung“.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostEmbeddingsAsync(CancellationToken ct)
    {
        var reason = await AiBlockerAsync(requireEmbedding: true, ct);
        if (reason is not null)
        {
            TempData["Error"] = reason;
            return RedirectToPage();
        }
        var count = await embeddings.SynchronizeAsync(ct);
        await audit.RecordAsync(AuditActions.JobsChanged, "maintenance", "embeddings", new { count }, ct: ct);
        TempData["Success"] = count == 0
            ? "Die semantische Suche ist auf dem aktuellen Stand – es fehlen keine Embeddings."
            : $"{Ui.Number(count)} Dokument(e) für die semantische Suche eingereiht.";
        return RedirectToPage();
    }

    /// <summary>Prüft gespeicherte Textebenen mit der aktuellen Qualitätslogik nach und lässt unbrauchbare per OCR neu erkennen.</summary>
    public async Task<IActionResult> OnPostTextQualityAsync(CancellationToken ct)
    {
        int checkedTotal = 0, requeued = 0;
        for (var batch = 0; batch < 20; batch++)
        {
            var review = await commands.ReviewTextQualityAsync(ct);
            checkedTotal += review.Checked;
            requeued += review.Requeued;
            if (review.Checked < 500) break;
        }
        await audit.RecordAsync(AuditActions.JobsChanged, "maintenance", "text-quality", new { @checked = checkedTotal, requeued }, ct: ct);
        TempData["Success"] = checkedTotal == 0
            ? "Alle Textebenen sind mit der aktuellen Prüflogik bewertet – nichts zu tun."
            : requeued == 0
                ? $"{Ui.Number(checkedTotal)} Dokument(e) geprüft, alle Textebenen sind brauchbar."
                : $"{Ui.Number(checkedTotal)} Dokument(e) geprüft; {Ui.Number(requeued)} mit unbrauchbarer Textebene zur Texterkennung (OCR) eingereiht. Den Fortschritt sehen Sie unter „Verarbeitung“.";
        return RedirectToPage();
    }

    /// <summary>Löscht Embeddings früherer (nicht mehr aktiver) Embedding-Modelle – nur auf Wunsch, damit ein Rückwechsel ohne Neuberechnung möglich bleibt.</summary>
    public async Task<IActionResult> OnPostPurgeEmbeddingsAsync(CancellationToken ct)
    {
        var removed = await embeddings.PurgeInactiveModelsAsync(ct);
        if (removed.Count > 0)
            await audit.RecordAsync(AuditActions.JobsChanged, "maintenance", "embeddings-purge",
                new { models = removed.Select(m => m.Name).ToArray(), embeddings = removed.Sum(m => m.Embeddings) }, ct: ct);
        TempData["Success"] = removed.Count == 0
            ? "Es gibt keine Embeddings früherer Modelle."
            : $"{Ui.Number(removed.Sum(m => m.Embeddings))} Embedding(s) von {string.Join(", ", removed.Select(m => m.Name))} entfernt.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostEmptyTrashAsync(CancellationToken ct)
    {
        var count = await commands.PurgeAsync(null, ct);
        if (count > 0) await audit.RecordAsync(AuditActions.DocumentPurged, "document", null, new { count, scope = "trash" }, ct: ct);
        TempData["Success"] = count == 0 ? "Der Papierkorb ist bereits leer." : $"{Ui.Number(count)} Dokument(e) endgültig gelöscht.";
        return RedirectToPage();
    }

    /// <summary>Ermittelt die Belegung der vom DMS verwalteten Verzeichnisse (zeitlich begrenzt, Quellen werden nicht gezählt).</summary>
    public async Task<IActionResult> OnGetDirectorySizesAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var options = storage.Value;
        (string Key, string Path)[] targets =
        [
            ("inbox", options.Inbox), ("originals", options.Originals), ("processed", options.Processed), ("thumbnails", options.Thumbnails),
            ("derived", options.Derived), ("exports", options.Exports), ("quarantine", options.Quarantine), ("temp", options.Temp),
        ];
        var result = await Task.Run(() => targets.Select(t => Measure(t.Key, t.Path, cts.Token)).ToList(), CancellationToken.None);
        return new JsonResult(result, LiveEventHub.JsonOptions);
    }

    /// <summary>Diagnosebericht als JSON (ohne Passwörter, Dokumentinhalte oder Benutzerdaten) – hilfreich bei der Fehlersuche.</summary>
    public async Task<IActionResult> OnGetDiagnosticsAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        var settings = await settingsService.GetAsync(ct);
        var status = await monitor.GetStatusAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var problems = await db.Events.AsNoTracking()
            .Where(e => e.Level == "Error" || e.Level == "Warning" || e.Level == "Critical")
            .OrderByDescending(e => e.Id).Take(200)
            .Select(e => new { e.Timestamp, e.Level, e.Category, e.Message, e.DocumentId, e.JobId })
            .ToListAsync(ct);
        var report = new
        {
            createdAt = time.GetUtcNow(),
            app = App,
            database = Database,
            stats = Stats,
            directories = Directories.Select(d => new { d.Key, d.Path, d.Exists, d.Mount?.FileSystem, d.TotalBytes, d.FreeBytes }),
            workers = Workers,
            backup = Backup,
            monitor = status,
            settings,
            recentProblems = problems,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions(LiveEventHub.JsonOptions) { WriteIndented = true });
        return File(json, "application/json", $"homedms-diagnose-{time.GetUtcNow().ToLocalTime():yyyyMMdd-HHmm}.json");
    }

    public static bool BackupIsStale(BackupStatus? backup, DateTimeOffset now) =>
        backup?.LastSuccess is not { } last || now - last > BackupWarnAge;

    /// <summary>Liest den von <c>scripts/backup.sh</c> geschriebenen Status. Unlesbare Dateien gelten als Fehler, fehlende als „noch nie“.</summary>
    internal static (BackupStatus? Status, string? Error) ReadBackupStatus(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return (null, null);
            var json = System.IO.File.ReadAllText(path);
            return (JsonSerializer.Deserialize<BackupStatus>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, $"Die Datei {path} ist nicht lesbar: {ex.Message}");
        }
    }

    private async Task<string?> AiBlockerAsync(bool requireEmbedding, CancellationToken ct, bool requireAutoClassify = true)
    {
        var settings = await settingsService.GetAsync(ct);
        if (!settings.Ai.Enabled) return "Die KI-Funktionen sind ausgeschaltet (Einstellungen → Allgemein).";
        if (!requireEmbedding && requireAutoClassify && !settings.Ai.AutoClassify) return "Die automatische Klassifizierung ist ausgeschaltet (Einstellungen → Allgemein).";
        if (requireEmbedding && (!settings.Search.SemanticEnabled || !settings.Ai.AutoEmbed))
            return "Die semantische Suche bzw. die automatische Embedding-Erzeugung ist ausgeschaltet (Einstellungen → Allgemein).";
        var state = await ollama.GetStatusAsync(refresh: true, ct);
        if (!state.Available) return $"Ollama ist unter {state.BaseUrl} nicht erreichbar{(state.Error is null ? "." : ": " + state.Error)}";
        var models = await resolver.ResolveAsync(ct, refresh: true);
        if (!requireEmbedding && models.Classification is null) return models.Problem ?? "Es ist kein Textmodell verfügbar (Einstellungen → KI-Modelle).";
        if (requireEmbedding && models.Embedding is null) return models.EmbeddingProblem ?? "Es ist kein Embedding-Modell installiert (Einstellungen → KI-Modelle).";
        return null;
    }

    private static DirectorySize Measure(string key, string path, CancellationToken ct)
    {
        long bytes = 0, files = 0;
        if (!Directory.Exists(path)) return new DirectorySize(key, 0, 0, true);
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                if (ct.IsCancellationRequested) return new DirectorySize(key, bytes, files, false);
                bytes += file.Length;
                files++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DirectorySize(key, bytes, files, false);
        }
        return new DirectorySize(key, bytes, files, true);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Now = time.GetUtcNow();
        App = BuildAppInfo();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        Database = await LoadDatabaseAsync(db, ct);
        Stats = await LoadCountsAsync(db, ct);
        Directories = BuildDirectories();
        Workers = await LoadWorkersAsync(db, ct);
        InactiveEmbeddingModels = await embeddings.ListInactiveModelsAsync(ct);
        OutdatedExtractions = await db.Steps.CountAsync(s => s.Step == PipelineStep.Extract && s.Status == StepStatus.Succeeded
                                                              && s.PipelineVersion < PipelineVersions.Extract && s.Document!.DeletedAt == null, ct);
        (Backup, BackupError) = ReadBackupStatus(BackupFilePath);
    }

    private AppInfo BuildAppInfo()
    {
        var informational = typeof(SystemModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
        var plus = informational.IndexOf('+');
        var version = plus < 0 ? informational : informational[..plus];
        var commit = plus < 0 ? null : informational[(plus + 1)..];
        if (commit is { Length: > 10 }) commit = commit[..10];
        DateTimeOffset started;
        using (var process = Process.GetCurrentProcess()) started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        return new AppInfo(version, commit, RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription, System.Environment.MachineName,
            environment.EnvironmentName, System.Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true", started);
    }

    private async Task<DatabaseInfo> LoadDatabaseAsync(DmsDbContext db, CancellationToken ct)
    {
        try
        {
            var version = await db.Database.SqlQuery<string>($"SELECT current_setting('server_version') AS \"Value\"").SingleAsync(ct);
            var size = await db.Database.SqlQuery<long>($"SELECT pg_database_size(current_database()) AS \"Value\"").SingleAsync(ct);
            var vector = await db.Database.SqlQuery<string>($"SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'").FirstOrDefaultAsync(ct);
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).Count();
            var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
            var tables = await db.Database.SqlQuery<TableSize>($"""
                SELECT relname AS "Name", n_live_tup AS "Rows", pg_total_relation_size(relid) AS "Bytes"
                FROM pg_stat_user_tables ORDER BY pg_total_relation_size(relid) DESC LIMIT 8
                """).ToListAsync(ct);
            return new DatabaseInfo(version, size, vector, applied, pending, tables, null);
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Datenbankinformationen konnten nicht gelesen werden.");
            return new DatabaseInfo(null, 0, null, 0, [], [], ex.Message);
        }
    }

    private static async Task<Counts> LoadCountsAsync(DmsDbContext db, CancellationToken ct)
    {
        var documents = await db.Documents.CountAsync(d => d.DeletedAt == null, ct);
        var trash = await db.Documents.CountAsync(d => d.DeletedAt != null, ct);
        var archiveBytes = await db.Documents.Where(d => d.DeletedAt == null).SumAsync(d => (long?)d.SizeBytes, ct) ?? 0;
        // Große Tabellen über die Statistik schätzen statt exakt zu zählen (schnell auch bei Millionen Zeilen).
        var estimates = await db.Database.SqlQuery<TableSize>($"""
            SELECT relname AS "Name", n_live_tup AS "Rows", 0::bigint AS "Bytes" FROM pg_stat_user_tables
            WHERE relname IN ('document_pages', 'document_chunks', 'document_embeddings', 'processing_jobs', 'processing_events', 'audit_events')
            """).ToListAsync(ct);
        long Estimate(string table) => estimates.FirstOrDefault(t => t.Name == table)?.Rows ?? 0;
        var users = await db.Users.CountAsync(ct);
        var sources = await db.Sources.CountAsync(ct);
        return new Counts(documents, trash, archiveBytes, Estimate("document_pages"), Estimate("document_chunks"), Estimate("document_embeddings"),
            users, sources, Estimate("processing_jobs"), Estimate("processing_events"), Estimate("audit_events"));
    }

    private List<DirectoryRow> BuildDirectories()
    {
        var options = storage.Value;
        var mounts = MountTable.Read();
        (string Key, string Label, string Path, bool Irreplaceable, string Description)[] entries =
        [
            ("data", "Datenverzeichnis", options.DataRoot, true, "Wurzel aller verwalteten Daten."),
            ("sources", "Quellen", options.Sources, true, "Ihre eingebundenen Archivordner. Werden nur gelesen, nie verändert."),
            ("inbox", "Eingang", options.Inbox, true, "Neue Dateien hier ablegen – sie werden automatisch übernommen."),
            ("originals", "Originale", options.Originals, true, "Verwaltete Kopien (Uploads, Eingang). Unersetzlich – unbedingt sichern."),
            ("processed", "Verarbeiteter Eingang", options.Processed, false,
                "Eingangsdateien nach der Übernahme (mit ursprünglichem Namen). Der Inhalt liegt zusätzlich unter „Originale“."),
            ("thumbnails", "Vorschaubilder", options.Thumbnails, false, "Durch erneute Verarbeitung neu erzeugbar."),
            ("derived", "OCR-PDFs & Vorschauen", options.Derived, false,
                "Durchsuchbare OCR-PDFs und konvertierte Vorschauen (Office, E-Mail). Durch erneute Verarbeitung neu erzeugbar – OCR dauert."),
            ("exports", "Exporte", options.Exports, false, "Erzeugte Exportpakete; können gelöscht werden."),
            ("quarantine", "Quarantäne", options.Quarantine, true,
                "Abgelehnte Eingangsdateien (zu groß oder beschädigt). Zu große Dateien gibt es nur hier – bitte prüfen, danach erneut einspielen oder löschen."),
            ("temp", "Temporär", options.Temp, false, "Arbeitsdateien; werden automatisch aufgeräumt."),
        ];
        var rows = new List<DirectoryRow>(entries.Length);
        foreach (var entry in entries)
        {
            var exists = Directory.Exists(entry.Path);
            long? total = null, free = null;
            if (exists)
            {
                try
                {
                    var drive = new DriveInfo(entry.Path);
                    total = drive.TotalSize;
                    free = drive.AvailableFreeSpace;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }
            rows.Add(new DirectoryRow(entry.Key, entry.Label, entry.Path, exists, entry.Irreplaceable, entry.Description,
                exists ? MountTable.Find(mounts, entry.Path) : null, total, free));
        }
        return rows;
    }

    private async Task<List<WorkerRow>> LoadWorkersAsync(DmsDbContext db, CancellationToken ct)
    {
        var threshold = Now - MonitorService.WorkerOnlineThreshold;
        var workers = await db.WorkerStatuses.AsNoTracking().OrderByDescending(w => w.HeartbeatAt).Take(10).ToListAsync(ct);
        return workers.Select(w => ToWorkerRow(w, w.HeartbeatAt > threshold)).ToList();
    }

    internal static WorkerRow ToWorkerRow(WorkerStatus worker, bool online)
    {
        string? Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool Flag(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        var languages = new List<string>();
        var tools = new List<ToolRow>();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(worker.Capabilities) ? "{}" : worker.Capabilities);
            var root = doc.RootElement;
            if (root.TryGetProperty("tesseractLanguages", out var langs) && langs.ValueKind == JsonValueKind.Array)
                languages.AddRange(langs.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).Where(l => l != "osd"));
            var ocrMyPdf = Text(root, "ocrMyPdf");
            var tesseract = Text(root, "tesseract");
            var libreOffice = Text(root, "libreOffice");
            tools.Add(new ToolRow("OCRmyPDF", "Texterkennung für PDFs (bevorzugt)", ocrMyPdf is not null, ocrMyPdf,
                ocrMyPdf is null ? "Ohne OCRmyPDF wird Tesseract direkt genutzt – das Ergebnis-PDF hat dann keine Textebene über dem Original." : null));
            tools.Add(new ToolRow("Tesseract", "OCR-Engine", tesseract is not null, tesseract, tesseract is null ? "Ohne Tesseract ist keine Texterkennung möglich." : null));
            tools.Add(new ToolRow("Seitenausrichtung (OSD)", "Automatisches Drehen gescannter Seiten", Flag(root, "osd"), null,
                Flag(root, "osd") ? null : "Sprachpaket „osd“ fehlt – gedrehte Seiten werden nicht automatisch korrigiert."));
            tools.Add(new ToolRow("pdftoppm (Poppler)", "Seitenbilder & Vorschaubilder", Flag(root, "pdftoppm"), null,
                Flag(root, "pdftoppm") ? null : "Ohne Poppler entstehen keine Vorschaubilder und keine Bild-Analyse."));
            tools.Add(new ToolRow("LibreOffice", "Office-Dokumente in PDF umwandeln", libreOffice is not null, libreOffice,
                libreOffice is null ? "Office-Dateien werden nur als Text indiziert, ohne PDF-Vorschau." : null));
        }
        catch (JsonException)
        {
        }
        return new WorkerRow(worker.WorkerId, worker.HostName, worker.Version, online, worker.StartedAt, worker.HeartbeatAt, tools, languages);
    }
}
