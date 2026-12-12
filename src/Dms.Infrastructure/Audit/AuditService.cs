using System.Text.Json;
using Dms.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Audit;

public sealed record AuditActor(Guid? UserId, string? UserName, string? IpAddress);

/// <summary>Liefert den aktuell handelnden Benutzer (Web: aus dem HTTP-Kontext, Worker: „System“).</summary>
public interface IAuditActorAccessor
{
    AuditActor Current { get; }
}

public sealed class SystemAuditActorAccessor : IAuditActorAccessor
{
    public AuditActor Current { get; } = new(null, "System", null);
}

public static class AuditActions
{
    public const string Login = "auth.login";
    public const string LoginFailed = "auth.login-failed";
    public const string Logout = "auth.logout";
    public const string Setup = "auth.setup";
    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";
    public const string UserDeleted = "user.deleted";
    public const string PasswordChanged = "user.password-changed";
    public const string DocumentUploaded = "document.uploaded";
    public const string DocumentUpdated = "document.updated";
    public const string DocumentDeleted = "document.deleted";
    public const string DocumentRestored = "document.restored";
    public const string DocumentPurged = "document.purged";
    public const string DocumentDownloaded = "document.downloaded";
    public const string DocumentReprocessed = "document.reprocessed";
    public const string SourceCreated = "source.created";
    public const string SourceUpdated = "source.updated";
    public const string SourceDeleted = "source.deleted";
    public const string SourceScanned = "source.scanned";
    public const string SettingsChanged = "settings.changed";
    public const string ModelPulled = "model.pulled";
    public const string ModelChanged = "model.changed";
    public const string ExportCreated = "export.created";
    public const string JobsChanged = "jobs.changed";
    public const string CatalogChanged = "catalog.changed";
    public const string RuleChanged = "rule.changed";
}

public sealed record AuditQuery(int Page = 1, int PageSize = 50, string? Action = null, string? User = null, string? EntityId = null);

public sealed record AuditPage(IReadOnlyList<AuditEvent> Items, int Total, int Page, int PageSize);

/// <summary>Protokolliert sicherheits- und datenrelevante Aktionen (wer hat wann was geändert). Fehler beim Schreiben dürfen die eigentliche Aktion nie verhindern.</summary>
public sealed class AuditService(IDbContextFactory<DmsDbContext> dbFactory, IAuditActorAccessor actor, TimeProvider time, ILogger<AuditService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public async Task RecordAsync(string action, string? entityType = null, string? entityId = null, object? details = null, AuditActor? actorOverride = null, CancellationToken ct = default)
    {
        var who = actorOverride ?? actor.Current;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.AuditEvents.Add(new AuditEvent
            {
                Timestamp = time.GetUtcNow(),
                UserId = who.UserId,
                UserName = Truncate(who.UserName, 200),
                Action = action,
                EntityType = entityType,
                EntityId = Truncate(entityId, 200),
                Details = details switch
                {
                    null => null,
                    string text => Truncate(text, 4000),
                    _ => Truncate(JsonSerializer.Serialize(details, JsonOptions), 4000),
                },
                IpAddress = Truncate(who.IpAddress, 64),
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Audit-Eintrag {Action} konnte nicht gespeichert werden.", action);
        }
    }

    public async Task<AuditPage> ListAsync(AuditQuery query, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var items = db.AuditEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Action)) items = items.Where(a => a.Action.StartsWith(query.Action));
        if (!string.IsNullOrWhiteSpace(query.User)) items = items.Where(a => a.UserName != null && EF.Functions.ILike(a.UserName, "%" + query.User + "%"));
        if (!string.IsNullOrWhiteSpace(query.EntityId)) items = items.Where(a => a.EntityId == query.EntityId);
        var pageSize = Math.Clamp(query.PageSize, 10, 200);
        var page = Math.Max(1, query.Page);
        var total = await items.CountAsync(ct);
        var list = await items.OrderByDescending(a => a.Timestamp).ThenByDescending(a => a.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new AuditPage(list, total, page, pageSize);
    }

    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
