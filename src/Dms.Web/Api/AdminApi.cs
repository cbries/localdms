using System.Collections.Concurrent;
using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Tax;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dms.Web.Api;

public sealed record PullRequest(string Model, bool Confirm);
public sealed record SelectModelsRequest(string? Classification, string? Extraction, string? Chat, string? Vision, string? Embedding);
public sealed record ThemeRequest(string Theme);
public sealed record SaveSearchRequest(string Name, string Query, bool ShowOnDashboard);

public sealed class PullState
{
    public required string Model { get; init; }
    public string Status { get; set; } = "Wird gestartet …";
    public long? Total { get; set; }
    public long? Completed { get; set; }
    public double? Percent { get; set; }
    public bool Done { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>
/// Lädt Ollama-Modelle im Hintergrund herunter. Ein Download läuft unabhängig von der Browserverbindung weiter;
/// die Oberfläche fragt den Fortschritt regelmäßig ab.
/// </summary>
public sealed class ModelPullManager(OllamaClient ollama, ModelResolver resolver, Notifier notifier, AuditService audit, ILogger<ModelPullManager> logger, IHostApplicationLifetime lifetime)
{
    private readonly ConcurrentDictionary<string, PullState> _pulls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public IReadOnlyList<PullState> States => _pulls.Values.OrderByDescending(p => p.StartedAt).ToList();

    /// <summary>Startet einen Download – oder liefert den bereits laufenden (Doppelklick, zweiter Tab).</summary>
    public PullState Start(string model)
    {
        lock (_gate)
        {
            if (_pulls.TryGetValue(model, out var running) && !running.Done) return running;
            var state = new PullState { Model = model };
            _pulls[model] = state;
            _ = Task.Run(() => RunAsync(state));
            return state;
        }
    }

    private async Task RunAsync(PullState state)
    {
        state.Status = "Download läuft …";
        var actor = audit;
        try
        {
            var progress = new Progress<PullProgress>(p =>
            {
                state.Status = p.Status;
                state.Total = p.Total;
                state.Completed = p.Completed;
                state.Percent = p.Total is > 0 && p.Completed is not null ? Math.Round(100.0 * p.Completed.Value / p.Total.Value, 1) : state.Percent;
            });
            await ollama.PullAsync(state.Model, progress, lifetime.ApplicationStopping);
            state.Status = "Fertig";
            state.Percent = 100;
            ollama.InvalidateCaches();
            resolver.Invalidate();
            await notifier.SettingsChangedAsync(lifetime.ApplicationStopping);
            await actor.RecordAsync(AuditActions.ModelPulled, "model", state.Model, null, new AuditActor(null, "System", null));
            logger.LogInformation("Modell {Model} wurde heruntergeladen.", state.Model);
        }
        catch (Exception ex)
        {
            state.Error = ex.Message;
            state.Status = "Fehlgeschlagen";
            logger.LogWarning(ex, "Download des Modells {Model} fehlgeschlagen.", state.Model);
        }
        finally
        {
            state.Done = true;
            state.FinishedAt = DateTimeOffset.UtcNow;
        }
    }
}

public static partial class DmsApi
{
    private static void MapAdmin(RouteGroupBuilder api)
    {
        var models = api.MapGroup("/models").RequireAuthorization(Roles.AdminPolicy);
        models.MapGet("/", GetModelsAsync);
        models.MapGet("/pulls", (ModelPullManager pulls) => Results.Ok(pulls.States));
        models.MapPost("/pull", (PullRequest request, ModelPullManager pulls, AuditService audit) =>
        {
            var model = (request.Model ?? string.Empty).Trim();
            if (!request.Confirm) return Results.Problem("Der Download muss ausdrücklich bestätigt werden.", statusCode: StatusCodes.Status400BadRequest);
            if (model.Length is 0 or > 200 || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return Results.Problem("Ungültiger Modellname.", statusCode: StatusCodes.Status400BadRequest);
            var state = pulls.Start(model);
            _ = audit.RecordAsync(AuditActions.ModelPulled, "model", model, new { started = true });
            return Results.Ok(state);
        });
        models.MapPost("/select", async (SelectModelsRequest request, SettingsService settings, Notifier notifier, AuditService audit, CancellationToken ct) =>
        {
            await settings.UpdateAsync(s =>
            {
                s.Ollama.ClassificationModel = (request.Classification ?? string.Empty).Trim();
                s.Ollama.ExtractionModel = (request.Extraction ?? string.Empty).Trim();
                s.Ollama.ChatModel = (request.Chat ?? string.Empty).Trim();
                s.Ollama.VisionModel = (request.Vision ?? string.Empty).Trim();
                s.Ollama.EmbeddingModel = (request.Embedding ?? string.Empty).Trim();
            }, ct);
            await notifier.SettingsChangedAsync(ct);
            await audit.RecordAsync(AuditActions.ModelChanged, "settings", "ollama.models", request, ct: ct);
            return Results.Ok(new { saved = true });
        });

        var sources = api.MapGroup("/sources").RequireAuthorization(Roles.AdminPolicy);
        sources.MapGet("/browse", Browse);
        sources.MapPost("/{id:guid}/scan", async (Guid id, bool? full, SourceManager manager, AuditService audit, CancellationToken ct) =>
        {
            var result = await manager.ScanAsync(id, full ?? true, ct);
            if (!result.Success) return Results.Problem(result.Error, statusCode: StatusCodes.Status400BadRequest);
            await audit.RecordAsync(AuditActions.SourceScanned, "source", id.ToString(), new { full = full ?? true }, ct: ct);
            return Results.Ok(new { jobId = result.ScanJobId });
        });

        api.MapGet("/tax/export/{format}", async (string format, int year, bool? potential, bool? confirmed, string? category,
            TaxExportService tax, AuditService audit, CancellationToken ct) =>
        {
            var filter = new TaxFilter(year, potential ?? true, confirmed ?? true, string.IsNullOrWhiteSpace(category) ? null : category);
            TaxExportFile file = format.ToLowerInvariant() switch
            {
                "csv" => await tax.ExportCsvAsync(filter, ct),
                "xlsx" => await tax.ExportXlsxAsync(filter, ct),
                "zip" => await tax.ExportZipAsync(filter, ct),
                _ => throw new BadHttpRequestException("Unbekanntes Exportformat."),
            };
            await audit.RecordAsync(AuditActions.ExportCreated, "tax", year.ToString(), new { format, filter.IncludePotential, filter.IncludeConfirmed, filter.CategoryKey }, ct: ct);
            // Exporte enthalten vertrauliche Belege: Die temporäre Datei wird nach dem Senden (oder Abbruch) sofort gelöscht.
            var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            return Results.Stream(stream, file.ContentType, file.FileName);
        });

        api.MapGet("/catalog/tags", async (string? q, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.Tags.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(t => EF.Functions.ILike(t.Name, "%" + q.Trim() + "%"));
            return Results.Ok(await query.OrderBy(t => t.Name).Take(50).Select(t => new { t.Id, t.Name, t.Color }).ToListAsync(ct));
        });

        api.MapGet("/catalog/correspondents", async (string? q, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.Correspondents.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(c => EF.Functions.ILike(c.Name, "%" + q.Trim() + "%"));
            return Results.Ok(await query.OrderBy(c => c.Name).Take(50).Select(c => new { c.Id, c.Name }).ToListAsync(ct));
        });

        api.MapPost("/me/theme", async (ThemeRequest request, HttpContext http, UserManager<AppUser> users, SignInManager<AppUser> signIn) =>
        {
            var theme = request.Theme is "light" or "dark" ? request.Theme : "system";
            if (await users.GetUserAsync(http.User) is { } user)
            {
                user.Theme = theme;
                await users.UpdateAsync(user);
                // Cookie neu ausstellen, damit der Theme-Claim sofort auf allen Seiten gilt.
                await signIn.RefreshSignInAsync(user);
            }
            return Results.Ok(new { theme });
        });

        api.MapPost("/searches", async (SaveSearchRequest request, HttpContext http, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            var name = (request.Name ?? string.Empty).Trim();
            if (name.Length is 0 or > 100) return Results.Problem("Bitte einen Namen (max. 100 Zeichen) angeben.", statusCode: StatusCodes.Status400BadRequest);
            var userId = http.User.GetUserId();
            if (userId is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var filters = (request.Query ?? string.Empty).Trim().TrimStart('?');
            if (filters.Length > 2000) return Results.Problem("Die Suche ist zu lang.", statusCode: StatusCodes.Status400BadRequest);
            var parsed = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(filters);
            var text = parsed.TryGetValue("q", out var q) ? q.ToString() : string.Empty;
            var search = new SavedSearch { UserId = userId.Value, Name = name, Query = text, Filters = filters, ShowOnDashboard = request.ShowOnDashboard };
            db.SavedSearches.Add(search);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { search.Id });
        });

        api.MapDelete("/searches/{id:guid}", async (Guid id, HttpContext http, IDbContextFactory<DmsDbContext> dbFactory, CancellationToken ct) =>
        {
            var userId = http.User.GetUserId();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var count = await db.SavedSearches.Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync(ct);
            return count == 0 ? Results.NotFound() : Results.Ok(new { count });
        });
    }

    private static async Task<IResult> GetModelsAsync(OllamaClient ollama, ModelResolver resolver, SettingsService settingsService, ModelPullManager pulls, CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        var status = await ollama.GetStatusAsync(true, ct);
        var configured = new
        {
            classification = settings.Ollama.ClassificationModel,
            extraction = settings.Ollama.ExtractionModel,
            chat = settings.Ollama.ChatModel,
            vision = settings.Ollama.VisionModel,
            embedding = settings.Ollama.EmbeddingModel,
        };
        if (!status.Available)
            return Results.Ok(new { available = false, status.Error, status.BaseUrl, configured, pulls = pulls.States, models = Array.Empty<object>() });

        var details = await ollama.ListModelDetailsAsync(ct);
        var running = await ollama.ListRunningAsync(ct);
        var resolved = await resolver.ResolveAsync(ct, refresh: true);
        var recommendation = ModelRecommender.Recommend(details, settings.Ollama.PreferredModels, settings.Ollama.PreferredEmbeddingModels);
        return Results.Ok(new
        {
            available = true,
            status.Version,
            status.BaseUrl,
            configured,
            resolved = new { resolved.Classification, resolved.Extraction, resolved.Chat, resolved.Vision, resolved.Embedding, resolved.Problem, resolved.EmbeddingProblem },
            recommendation,
            preferred = settings.Ollama.PreferredModels,
            preferredEmbedding = settings.Ollama.PreferredEmbeddingModels,
            pulls = pulls.States,
            models = details.Select(m => new
            {
                m.Name, m.Family, m.ParameterSize, m.SizeBytes, size = Ui.Size(m.SizeBytes), m.ContextLength, m.EmbeddingLength, m.Capabilities,
                vision = m.SupportsVision, embedding = m.SupportsEmbedding, completion = m.SupportsCompletion,
                loaded = running.Any(r => ModelRecommender.SameModel(r.Name, m.Name)),
            }),
        });
    }

    private static IResult Browse(string? path, IOptions<StorageOptions> storage)
    {
        var roots = storage.Value.EffectiveSourceRoots.Select(PathGuard.NormalizeRoot).Distinct().ToList();
        if (string.IsNullOrWhiteSpace(path))
        {
            return Results.Ok(new
            {
                path = (string?)null,
                parent = (string?)null,
                roots,
                directories = roots.Select(r => new { name = r, path = r, exists = Directory.Exists(r) }),
                fileCount = 0,
                supportedCount = 0,
            });
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Results.Problem("Ungültiger Pfad.", statusCode: StatusCodes.Status400BadRequest);
        }
        if (!PathGuard.IsWithinAny(roots, full))
            return Results.Problem("Der Pfad liegt außerhalb der freigegebenen Quellverzeichnisse.", statusCode: StatusCodes.Status403Forbidden);
        if (!Directory.Exists(full)) return Results.Problem("Verzeichnis nicht gefunden.", statusCode: StatusCodes.Status404NotFound);

        var directories = new List<object>();
        int files = 0, supported = 0;
        try
        {
            foreach (var dir in new DirectoryInfo(full).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (PathGuard.IsIgnoredDirectoryName(dir.Name) || dir.LinkTarget is not null) continue;
                directories.Add(new { name = dir.Name, path = dir.FullName, exists = true });
                if (directories.Count >= 500) break;
            }
            foreach (var file in new DirectoryInfo(full).EnumerateFiles())
            {
                if (++files > 20000) break;
                if (FileFormats.FromFileName(file.Name) is not null) supported++;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return Results.Problem("Verzeichnis kann nicht gelesen werden: " + ex.Message, statusCode: StatusCodes.Status403Forbidden);
        }

        var isRoot = roots.Any(r => string.Equals(PathGuard.NormalizeRoot(r), PathGuard.NormalizeRoot(full), StringComparison.Ordinal));
        var parent = isRoot ? null : Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
        return Results.Ok(new { path = full, parent, roots, directories, fileCount = files, supportedCount = supported });
    }
}
