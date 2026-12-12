using System.Text.Json;
using Dms.Core.Domain;
using Dms.Core.Jobs;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Infrastructure;

public sealed record WorkerInfo(string WorkerId, string HostName, bool Online, DateTimeOffset HeartbeatAt, DateTimeOffset StartedAt, string Version,
    JsonElement Metrics, JsonElement Capabilities);

public sealed record RunningJob(long Id, string Type, string Lane, Guid? DocumentId, string? Title, string? Progress, int? Percent,
    DateTimeOffset? StartedAt, string? Worker);

public sealed record LaneStats(string Key, string Lane, int Pending, int Running, int Failed, double PerMinute, int? AvgDurationMs, int? EtaSeconds);

public sealed record DocumentStats(int Total, int Pending, int Processing, int Searchable, int Completed, int Failed, int Trash,
    int OcrDone, int OcrPending, int AiDone, int AiPending, int AiFailed, int NeedsReview, int EmbeddedDocuments, string? EmbeddingModel);

public sealed record AiInfo(bool Enabled, bool OllamaAvailable, string? OllamaVersion, string? OllamaError, string BaseUrl,
    string? TextModel, string? VisionModel, string? EmbeddingModel, string? Problem, string? EmbeddingProblem);

public sealed record MonitorStatus(
    DateTimeOffset Timestamp,
    bool Paused,
    IReadOnlyList<WorkerInfo> Workers,
    IReadOnlyList<LaneStats> Lanes,
    int Pending,
    int Running,
    int Failed,
    int CompletedLastHour,
    int FailedLastHour,
    int? EtaSeconds,
    IReadOnlyList<RunningJob> RunningJobs,
    DocumentStats Documents,
    AiInfo Ai);

/// <summary>Kurzfassung für die Statusanzeige im Seitenkopf (wird regelmäßig abgefragt).</summary>
/// <remarks><c>Pending</c>/<c>Running</c>/<c>Failed</c> zählen Jobs, <c>Processing</c> zählt Dokumente, die noch nicht fertig verarbeitet sind.</remarks>
public sealed record MonitorSummary(int Pending, int Running, int Failed, bool WorkerOnline, bool Paused, int Inbox, int Processing);

/// <summary>Erstellt Statusübersichten für Monitoring-Seite, Seitenkopf und Startseite.</summary>
public sealed class MonitorService(
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    SettingsService settingsService,
    OllamaClient ollama,
    ModelResolver resolver,
    EmbeddingService embeddings,
    TimeProvider time)
{
    public static readonly TimeSpan WorkerOnlineThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CoverageCacheDuration = TimeSpan.FromSeconds(20);

    private EmbeddingCoverage? _coverage;
    private DateTimeOffset _coverageAt;

    public async Task<MonitorSummary> GetSummaryAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var snapshot = await queue.GetSnapshotAsync(ct);
        var threshold = time.GetUtcNow() - WorkerOnlineThreshold;
        var online = await db.WorkerStatuses.AnyAsync(w => w.HeartbeatAt > threshold, ct);
        var settings = await settingsService.GetAsync(ct);
        var inbox = await db.Documents.CountAsync(d => d.DeletedAt == null && d.ReviewStatus != ReviewStatus.Reviewed, ct);
        var processing = await db.Documents.CountAsync(d => d.DeletedAt == null && (d.Status == DocumentStatus.Pending || d.Status == DocumentStatus.Processing), ct);
        return new MonitorSummary(snapshot.Pending, snapshot.Running, snapshot.Failed, online, settings.Processing.Paused, inbox, processing);
    }

    public async Task<MonitorStatus> GetStatusAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await settingsService.GetAsync(ct);
        var snapshot = await queue.GetSnapshotAsync(ct);

        var workerRows = await db.WorkerStatuses.AsNoTracking().OrderByDescending(w => w.HeartbeatAt).Take(10).ToListAsync(ct);
        var workers = workerRows.Select(w => new WorkerInfo(w.WorkerId, w.HostName, now - w.HeartbeatAt < WorkerOnlineThreshold, w.HeartbeatAt, w.StartedAt,
            w.Version, ParseJson(w.Metrics), ParseJson(w.Capabilities))).ToList();

        var running = await (
            from j in db.Jobs.AsNoTracking()
            where j.Status == JobStatus.Running
            orderby j.StartedAt
            join d in db.Documents on j.DocumentId equals d.Id into docs
            from d in docs.DefaultIfEmpty()
            join s in db.Sources on j.SourceId equals s.Id into sources
            from s in sources.DefaultIfEmpty()
            select new { j.Id, j.Type, j.Lane, j.DocumentId, Title = d != null ? (d.Title ?? d.OriginalFileName) : s != null ? s.Name : null, j.ProgressMessage, j.ProgressPercent, j.StartedAt, j.LockedBy })
            .Take(25).ToListAsync(ct);

        var window = now.AddMinutes(-15);
        var hour = now.AddHours(-1);
        var finished = await db.Jobs.AsNoTracking()
            .Where(j => j.Status == JobStatus.Succeeded && j.FinishedAt > hour)
            .GroupBy(j => j.Lane)
            .Select(g => new { Lane = g.Key, Recent = g.Count(j => j.FinishedAt > window), Avg = g.Average(j => (double?)j.DurationMs) })
            .ToListAsync(ct);

        var lanes = new List<LaneStats>();
        int? totalEta = 0;
        foreach (var lane in Enum.GetValues<JobLane>())
        {
            var counts = snapshot.Lanes.FirstOrDefault(l => l.Lane == lane) ?? new LaneCounts(lane, 0, 0, 0);
            var stats = finished.FirstOrDefault(f => f.Lane == lane);
            var perMinute = stats is null ? 0 : Math.Round(stats.Recent / 15.0, 2);
            int? eta = counts.Pending == 0 ? 0 : perMinute > 0 ? (int)Math.Ceiling(counts.Pending / perMinute * 60) : null;
            totalEta = eta is null || totalEta is null ? null : Math.Max(totalEta.Value, eta.Value);
            lanes.Add(new LaneStats(lane.ToString(), LaneLabel(lane), counts.Pending, counts.Running, counts.Failed, perMinute, stats?.Avg is { } avg ? (int)avg : null, eta));
        }

        var documents = await GetDocumentStatsAsync(db, ct);
        var ai = await GetAiInfoAsync(settings, ct);

        return new MonitorStatus(now, settings.Processing.Paused, workers, lanes, snapshot.Pending, snapshot.Running, snapshot.Failed,
            snapshot.CompletedLastHour, snapshot.FailedLastHour, snapshot.Pending == 0 ? 0 : totalEta,
            running.Select(r => new RunningJob(r.Id, TypeLabel(r.Type), LaneLabel(r.Lane), r.DocumentId, r.Title, r.ProgressMessage, r.ProgressPercent, r.StartedAt, r.LockedBy)).ToList(),
            documents, ai);
    }

    public async Task<DocumentStats> GetDocumentStatsAsync(DmsDbContext db, CancellationToken ct)
    {
        var stats = await db.Documents.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(d => d.DeletedAt == null),
                Pending = g.Count(d => d.DeletedAt == null && d.Status == DocumentStatus.Pending),
                Processing = g.Count(d => d.DeletedAt == null && d.Status == DocumentStatus.Processing),
                Searchable = g.Count(d => d.DeletedAt == null && d.Status == DocumentStatus.Searchable),
                Completed = g.Count(d => d.DeletedAt == null && d.Status == DocumentStatus.Completed),
                Failed = g.Count(d => d.DeletedAt == null && d.Status == DocumentStatus.Failed),
                Trash = g.Count(d => d.DeletedAt != null),
                OcrDone = g.Count(d => d.DeletedAt == null && d.OcrStatus != OcrStatus.Pending),
                OcrPending = g.Count(d => d.DeletedAt == null && d.OcrStatus == OcrStatus.Pending),
                AiDone = g.Count(d => d.DeletedAt == null && d.AiStatus == AiStatus.Completed),
                AiPending = g.Count(d => d.DeletedAt == null && d.AiStatus == AiStatus.Pending),
                AiFailed = g.Count(d => d.DeletedAt == null && (d.AiStatus == AiStatus.Failed || d.AiStatus == AiStatus.Unavailable)),
                NeedsReview = g.Count(d => d.DeletedAt == null && d.ReviewStatus != ReviewStatus.Reviewed),
            })
            .FirstOrDefaultAsync(ct);

        var coverage = await GetCoverageAsync(ct);
        return stats is null
            ? new DocumentStats(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, coverage?.EmbeddedDocuments ?? 0, coverage?.ActiveModel)
            : new DocumentStats(stats.Total, stats.Pending, stats.Processing, stats.Searchable, stats.Completed, stats.Failed, stats.Trash,
                stats.OcrDone, stats.OcrPending, stats.AiDone, stats.AiPending, stats.AiFailed, stats.NeedsReview,
                coverage?.EmbeddedDocuments ?? 0, coverage?.ActiveModel);
    }

    public async Task<AiInfo> GetAiInfoAsync(DmsSettings settings, CancellationToken ct)
    {
        var status = await ollama.GetStatusAsync(false, ct);
        var models = status.Available ? await resolver.ResolveAsync(ct) : ResolvedModels.None;
        return new AiInfo(settings.Ai.Enabled, status.Available, status.Version, status.Error, status.BaseUrl,
            models.Classification, models.Vision, models.Embedding, status.Available ? models.Problem : status.Error, models.EmbeddingProblem);
    }

    private async Task<EmbeddingCoverage?> GetCoverageAsync(CancellationToken ct)
    {
        if (_coverage is not null && time.GetUtcNow() - _coverageAt < CoverageCacheDuration) return _coverage;
        try
        {
            _coverage = await embeddings.GetCoverageAsync(ct);
            _coverageAt = time.GetUtcNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Abdeckung ist nur eine Zusatzinformation – fehlende pgvector-Daten sollen das Monitoring nicht verhindern.
        }
        return _coverage;
    }

    private static JsonElement ParseJson(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // default(JsonElement) ließe sich nicht serialisieren – daher ein leeres Objekt liefern.
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    public static string LaneLabel(JobLane lane) => lane switch
    {
        JobLane.Io => "Import & Dateien",
        JobLane.Ocr => "Text & OCR",
        JobLane.Ai => "KI & Embeddings",
        _ => lane.ToString(),
    };

    public static string TypeLabel(JobType type) => JobRules.DisplayName(type);
}
