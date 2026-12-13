using System.Text;
using System.Text.Json;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Logging;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Api;

public sealed record EditRequest(Dictionary<string, string?> Values, bool RememberRule = false);
public sealed record ReviewRequest(bool Reviewed = true);
public sealed record ReprocessRequest(string? Scope);
public sealed record BulkRequest(List<Guid> Ids, string Action, string? Scope = null, Dictionary<string, string?>? Values = null, string? Tag = null);
public sealed record AskRequest(string Question, List<AssistantTurn>? History, List<Guid>? DocumentIds);

/// <summary>HTTP-API für die Weboberfläche (JSON, Cookie-Authentifizierung, Antiforgery-Header bei Schreibzugriffen).</summary>
public static partial class DmsApi
{
    public static void MapDmsApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter<ApiAntiforgeryFilter>();
        MapDocuments(api.MapGroup("/documents"));
        MapJobs(api.MapGroup("/jobs"));
        MapMonitor(api.MapGroup("/monitor"));
        api.MapPost("/assistant/ask", AskAsync);
        MapAdmin(api);
    }

    private static void MapDocuments(RouteGroupBuilder docs)
    {
        docs.MapGet("/{id:guid}/file/{kind}", (HttpContext http, Guid id, string kind, bool? download, FileResponder files, CancellationToken ct) =>
            Enum.TryParse<DocumentFileKind>(kind, true, out var parsed)
                ? files.DocumentFileAsync(http, id, parsed, download == true, ct)
                : Task.FromResult(Results.NotFound()));

        docs.MapGet("/{id:guid}/thumbnail", (HttpContext http, Guid id, FileResponder files, CancellationToken ct) => files.ThumbnailAsync(http, id, ct));

        docs.MapGet("/{id:guid}/text", async (Guid id, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var pages = await db.Pages.AsNoTracking().Where(p => p.DocumentId == id).OrderBy(p => p.PageNumber)
                .Select(p => new { page = p.PageNumber, text = p.Text, source = p.Source.ToString(), quality = p.Quality.ToString(), confidence = p.OcrConfidence, indexed = p.IsIndexed })
                .ToListAsync(ct);
            return Results.Ok(pages);
        });

        docs.MapGet("/{id:guid}/status", async (Guid id, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var status = await db.Documents.AsNoTracking().Where(d => d.Id == id)
                .Select(d => new { d.Status, d.OcrStatus, d.AiStatus, d.ReviewStatus, d.UpdatedAt, d.ErrorMessage, d.Title })
                .FirstOrDefaultAsync(ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });

        docs.MapPost("/{id:guid}", async (Guid id, EditRequest request, HttpContext http, DocumentCommands commands, AuditService audit, CancellationToken ct) =>
        {
            var result = await commands.EditAsync(id, new DocumentEdit(request.Values ?? [], request.RememberRule), http.User.GetUserId(), ct);
            if (!result.Success) return Results.Problem(result.Error, statusCode: StatusCodes.Status400BadRequest);
            if (result.Changed is { Count: > 0 })
                await audit.RecordAsync(AuditActions.DocumentUpdated, "document", id.ToString(), new { fields = result.Changed, rule = result.RuleCreated }, ct: ct);
            return Results.Ok(result);
        }).RequireAuthorization(Roles.EditorsPolicy);

        docs.MapPost("/{id:guid}/review", async (Guid id, ReviewRequest request, HttpContext http, DocumentCommands commands, CancellationToken ct) =>
        {
            var count = await commands.MarkReviewedAsync([id], request.Reviewed, http.User.GetUserId(), ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.EditorsPolicy);

        docs.MapPost("/{id:guid}/reprocess", async (Guid id, ReprocessRequest request, DocumentCommands commands, AuditService audit, CancellationToken ct) =>
        {
            var scope = ParseScope(request.Scope);
            var count = await commands.ReprocessAsync([id], scope, ct);
            await audit.RecordAsync(AuditActions.DocumentReprocessed, "document", id.ToString(), new { scope = scope.ToString() }, ct: ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.EditorsPolicy);

        docs.MapPost("/bulk", BulkAsync).RequireAuthorization(Roles.EditorsPolicy);

        docs.MapPost("/upload", async (HttpContext http, UploadService uploads, CancellationToken ct) =>
        {
            if (!http.Request.HasFormContentType) return Results.Problem("Erwartet wird multipart/form-data.", statusCode: StatusCodes.Status415UnsupportedMediaType);
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            try
            {
                var results = await uploads.ReceiveAsync(http.Request, http.User.GetUserId(), ct);
                return Results.Ok(results.Select(r => new { r.FileName, r.Outcome, label = UploadService.OutcomeLabel(r.Outcome), r.DocumentId, r.Message, r.Success }));
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        }).RequireAuthorization(Roles.EditorsPolicy);
    }

    internal static ReprocessScope ParseScope(string? scope) =>
        Enum.TryParse<ReprocessScope>(scope, true, out var parsed) ? parsed : ReprocessScope.Full;

    private static async Task<IResult> BulkAsync(BulkRequest request, HttpContext http, DocumentCommands commands, AuditService audit, CancellationToken ct)
    {
        var ids = (request.Ids ?? []).Distinct().Take(5000).ToList();
        if (ids.Count == 0) return Results.Problem("Keine Dokumente ausgewählt.", statusCode: StatusCodes.Status400BadRequest);
        var userId = http.User.GetUserId();
        int count;
        switch (request.Action?.ToLowerInvariant())
        {
            case "review":
                count = await commands.MarkReviewedAsync(ids, true, userId, ct);
                break;
            case "unreview":
                count = await commands.MarkReviewedAsync(ids, false, userId, ct);
                break;
            case "trash":
                count = await commands.MoveToTrashAsync(ids, ct);
                await audit.RecordAsync(AuditActions.DocumentDeleted, "document", null, new { ids, count }, ct: ct);
                break;
            case "restore":
                count = await commands.RestoreAsync(ids, ct);
                await audit.RecordAsync(AuditActions.DocumentRestored, "document", null, new { ids, count }, ct: ct);
                break;
            case "purge":
                if (!http.User.IsAdmin()) return Results.Forbid();
                count = await commands.PurgeAsync(ids, ct);
                await audit.RecordAsync(AuditActions.DocumentPurged, "document", null, new { ids, count }, ct: ct);
                break;
            case "reprocess":
                count = await commands.ReprocessAsync(ids, ParseScope(request.Scope), ct);
                await audit.RecordAsync(AuditActions.DocumentReprocessed, "document", null, new { ids, scope = request.Scope, count }, ct: ct);
                break;
            case "add-tag":
            {
                if (string.IsNullOrWhiteSpace(request.Tag)) return Results.Problem("Kein Tag angegeben.", statusCode: StatusCodes.Status400BadRequest);
                var (added, tagName) = await commands.AddTagAsync(ids, request.Tag, ct);
                if (tagName is null) return Results.Problem("Ungültiger Tag.", statusCode: StatusCodes.Status400BadRequest);
                count = added;
                await audit.RecordAsync(AuditActions.DocumentUpdated, "document", null, new { ids, addTag = tagName, count }, ct: ct);
                break;
            }
            case "edit":
            {
                var values = (request.Values ?? []).Where(v => DocumentCommands.IsEditable(v.Key) && v.Key is not FieldKeys.Title and not FieldKeys.Summary)
                    .ToDictionary(v => v.Key, v => v.Value);
                if (values.Count == 0) return Results.Problem("Keine Änderungen angegeben.", statusCode: StatusCodes.Status400BadRequest);
                count = 0;
                var errors = new List<string>();
                foreach (var id in ids)
                {
                    var result = await commands.EditAsync(id, new DocumentEdit(new Dictionary<string, string?>(values)), userId, ct);
                    if (result.Success) count++;
                    else if (result.Error is not null && errors.Count < 5) errors.Add(result.Error);
                }
                await audit.RecordAsync(AuditActions.DocumentUpdated, "document", null, new { ids, fields = values.Keys, count }, ct: ct);
                if (errors.Count > 0) return Results.Ok(new { count, errors });
                break;
            }
            default:
                return Results.Problem("Unbekannte Aktion.", statusCode: StatusCodes.Status400BadRequest);
        }
        return Results.Ok(new { count });
    }

    private static void MapJobs(RouteGroupBuilder jobs)
    {
        jobs.MapGet("/", async (string? status, string? lane, int? page, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.Jobs.AsNoTracking();
            if (Enum.TryParse<JobStatus>(status, true, out var s)) query = query.Where(j => j.Status == s);
            if (Enum.TryParse<JobLane>(lane, true, out var l)) query = query.Where(j => j.Lane == l);
            var size = 50;
            var current = Math.Max(1, page ?? 1);
            var total = await query.CountAsync(ct);
            var items = await (
                from j in query
                orderby j.Status == JobStatus.Running descending, j.Id descending
                join d in db.Documents on j.DocumentId equals d.Id into docs
                from d in docs.DefaultIfEmpty()
                join src in db.Sources on j.SourceId equals src.Id into sources
                from src in sources.DefaultIfEmpty()
                select new
                {
                    j.Id, j.Type, j.Lane, j.Status, j.Priority, j.Attempts, j.MaxAttempts, j.CreatedAt, j.StartedAt, j.FinishedAt, j.AvailableAt,
                    j.DurationMs, j.LastError, j.ProgressMessage, j.ProgressPercent, j.DocumentId, j.LockedBy,
                    Title = d != null ? (d.Title ?? d.OriginalFileName) : src != null ? src.Name : null,
                })
                .Skip((current - 1) * size).Take(size).ToListAsync(ct);
            return Results.Ok(new
            {
                total, page = current, pageSize = size,
                items = items.Select(i => new
                {
                    i.Id, type = MonitorService.TypeLabel(i.Type), lane = MonitorService.LaneLabel(i.Lane), laneKey = i.Lane.ToString(), status = i.Status.ToString(),
                    statusLabel = Ui.Job(i.Status).Label, i.Priority, i.Attempts, i.MaxAttempts, i.CreatedAt, i.StartedAt, i.FinishedAt, i.AvailableAt,
                    i.DurationMs, i.LastError, i.ProgressMessage, i.ProgressPercent, i.DocumentId, i.Title, i.LockedBy,
                }),
            });
        });

        jobs.MapPost("/{id:long}/cancel", async (long id, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            var count = await queue.CancelAsync(id, ct);
            await audit.RecordAsync(AuditActions.JobsChanged, "job", id.ToString(), new { action = "cancel" }, ct: ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.EditorsPolicy);

        jobs.MapPost("/{id:long}/retry", async (long id, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            var count = await queue.RetryAsync(id, ct);
            await audit.RecordAsync(AuditActions.JobsChanged, "job", id.ToString(), new { action = "retry" }, ct: ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.EditorsPolicy);

        jobs.MapPost("/retry-failed", async (JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            var count = await queue.RetryAsync(null, ct);
            await audit.RecordAsync(AuditActions.JobsChanged, "job", null, new { action = "retry-failed", count }, ct: ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.EditorsPolicy);

        jobs.MapPost("/cancel-pending", async (string? lane, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            JobLane? parsed = Enum.TryParse<JobLane>(lane, true, out var l) ? l : null;
            var count = await queue.CancelAllPendingAsync(parsed, ct);
            await audit.RecordAsync(AuditActions.JobsChanged, "job", null, new { action = "cancel-pending", lane = parsed?.ToString(), count }, ct: ct);
            return Results.Ok(new { count });
        }).RequireAuthorization(Roles.AdminPolicy);

        jobs.MapPost("/pause", (SettingsService settings, Notifier notifier, AuditService audit, CancellationToken ct) => SetPausedAsync(true, settings, notifier, audit, ct))
            .RequireAuthorization(Roles.AdminPolicy);
        jobs.MapPost("/resume", (SettingsService settings, Notifier notifier, AuditService audit, CancellationToken ct) => SetPausedAsync(false, settings, notifier, audit, ct))
            .RequireAuthorization(Roles.AdminPolicy);
    }

    private static async Task<IResult> SetPausedAsync(bool paused, SettingsService settings, Notifier notifier, AuditService audit, CancellationToken ct)
    {
        await settings.UpdateAsync(s => s.Processing.Paused = paused, ct);
        await notifier.SettingsChangedAsync(ct);
        await audit.RecordAsync(AuditActions.SettingsChanged, "settings", "processing.paused", new { paused }, ct: ct);
        return Results.Ok(new { paused });
    }

    private static void MapMonitor(RouteGroupBuilder monitor)
    {
        monitor.MapGet("/status", (MonitorService service, CancellationToken ct) => service.GetStatusAsync(ct));
        monitor.MapGet("/summary", (MonitorService service, CancellationToken ct) => service.GetSummaryAsync(ct));
        monitor.MapGet("/stream", StreamAsync);

        monitor.MapGet("/logs", async (string? level, string? q, Guid? documentId, long? jobId, string? source, long? before, int? limit,
            IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var lines = await FilterLogs(db, level, q, documentId, jobId, source, before)
                .OrderByDescending(e => e.Id).Take(Math.Clamp(limit ?? 500, 1, 2000))
                .Select(e => new LogLine(e.Id, e.Timestamp, e.Level, e.Category, e.Message, e.Exception, e.DocumentId, e.JobId, e.Source))
                .ToListAsync(ct);
            lines.Reverse();
            return Results.Ok(lines);
        }).RequireAuthorization(Roles.EditorsPolicy);

        monitor.MapGet("/logs/download", async (HttpContext http, string? level, string? q, Guid? documentId, long? jobId, string? source,
            IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var lines = await FilterLogs(db, level, q, documentId, jobId, source, null)
                .OrderByDescending(e => e.Id).Take(50_000).ToListAsync(ct);
            var builder = new StringBuilder();
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var e = lines[i];
                builder.Append(e.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ')
                    .Append(e.Level.PadRight(11)).Append(' ').Append('[').Append(e.Source ?? "-").Append("] ")
                    .Append(e.Category).Append(": ").AppendLine(e.Message);
                if (!string.IsNullOrEmpty(e.Exception)) builder.AppendLine(e.Exception);
            }
            var fileName = $"homedms-log-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.log";
            return Results.File(Encoding.UTF8.GetBytes(builder.ToString()), "text/plain; charset=utf-8", fileName);
        }).RequireAuthorization(Roles.EditorsPolicy);
    }

    private static IQueryable<ProcessingEvent> FilterLogs(DmsDbContext db, string? level, string? q, Guid? documentId, long? jobId, string? source, long? before)
    {
        var query = db.Events.AsNoTracking();
        if (before is not null) query = query.Where(e => e.Id < before);
        if (documentId is not null) query = query.Where(e => e.DocumentId == documentId);
        if (jobId is not null) query = query.Where(e => e.JobId == jobId);
        if (source == "tool") query = query.Where(e => e.Category.StartsWith(DbLoggerProvider.ToolCategoryPrefix));
        else if (!string.IsNullOrWhiteSpace(source)) query = query.Where(e => e.Source != null && e.Source.StartsWith(source));
        switch (level?.ToLowerInvariant())
        {
            case "warning":
                query = query.Where(e => e.Level == "Warning" || e.Level == "Error" || e.Level == "Critical");
                break;
            case "error":
                query = query.Where(e => e.Level == "Error" || e.Level == "Critical");
                break;
            case "information":
                query = query.Where(e => e.Level != "Debug" && e.Level != "Trace");
                break;
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(e => EF.Functions.ILike(e.Message, pattern) || EF.Functions.ILike(e.Category, pattern));
        }
        return query;
    }

    /// <summary>Server-Sent Events: Status-Schnappschüsse, neue Logzeilen und Dokumentänderungen in Echtzeit.</summary>
    private static async Task StreamAsync(HttpContext http, string? topics, LiveEventHub hub, MonitorService monitor, CancellationToken ct)
    {
        var selected = LiveTopics.None;
        foreach (var topic in (topics ?? "status,logs,documents").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<LiveTopics>(topic, true, out var parsed)) selected |= parsed;
        if (selected == LiveTopics.None) selected = LiveTopics.All;
        // Protokolle enthalten Pfade und Fehlerdetails – wie /logs nur für Rollen mit Schreibrechten.
        if (!http.User.IsEditor()) selected &= ~LiveTopics.Logs;

        http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        using var subscription = hub.Subscribe(selected);
        var writer = http.Response.Body;
        await WriteEventAsync(writer, new LiveMessage("hello", JsonSerializer.Serialize(new { topics = selected.ToString() }, LiveEventHub.JsonOptions)), ct);
        await writer.WriteAsync("retry: 3000\n\n"u8.ToArray(), ct);

        if (selected.HasFlag(LiveTopics.Logs)
            && long.TryParse(http.Request.Headers["Last-Event-ID"].FirstOrDefault() ?? http.Request.Query["lastEventId"].FirstOrDefault(), out var lastId) && lastId > 0)
        {
            var missed = await hub.LoadLogsAfterAsync(lastId, 1000, ct);
            if (missed.Count > 0)
                await WriteEventAsync(writer, new LiveMessage("logs", JsonSerializer.Serialize(missed, LiveEventHub.JsonOptions), missed[^1].Id), ct);
        }
        if (selected.HasFlag(LiveTopics.Status))
            await WriteEventAsync(writer, new LiveMessage("status", JsonSerializer.Serialize(await monitor.GetStatusAsync(ct), LiveEventHub.JsonOptions)), ct);
        await writer.FlushAsync(ct);

        var reader = subscription.Channel.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    if (!await reader.WaitToReadAsync(timeout.Token)) break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await writer.WriteAsync(": ping\n\n"u8.ToArray(), ct);
                    await writer.FlushAsync(ct);
                    continue;
                }
                while (reader.TryRead(out var message)) await WriteEventAsync(writer, message, ct);
                await writer.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Browser hat die Verbindung geschlossen.
        }
        catch (IOException)
        {
        }
    }

    private static async Task WriteEventAsync(Stream stream, LiveMessage message, CancellationToken ct)
    {
        var builder = new StringBuilder();
        if (message.Id is not null) builder.Append("id: ").Append(message.Id).Append('\n');
        builder.Append("event: ").Append(message.Event).Append('\n');
        foreach (var line in message.Data.Split('\n')) builder.Append("data: ").Append(line).Append('\n');
        builder.Append('\n');
        await stream.WriteAsync(Encoding.UTF8.GetBytes(builder.ToString()), ct);
    }

    private static async Task AskAsync(HttpContext http, [FromBody] AskRequest request, AssistantService assistant, CancellationToken ct)
    {
        http.Response.ContentType = "application/x-ndjson; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var question = (request.Question ?? string.Empty).Trim();
        if (question.Length == 0)
        {
            await WriteNdjsonAsync(http, new AssistantEvent("error", "Bitte eine Frage eingeben."), ct);
            return;
        }
        if (question.Length > AssistantService.MaxQuestionLength) question = question[..AssistantService.MaxQuestionLength];
        var history = (request.History ?? []).Where(t => t.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(t.Content)).TakeLast(8).ToList();

        try
        {
            await foreach (var item in assistant.AskAsync(new AssistantRequest(question, history, request.DocumentIds), ct))
                await WriteNdjsonAsync(http, item, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WriteNdjsonAsync<T>(HttpContext http, T item, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(item, LiveEventHub.JsonOptions);
        await http.Response.WriteAsync(json + "\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
