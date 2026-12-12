using System.Security.Claims;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Infrastructure;

public static class ClaimsPrincipalExtensions
{
    public static Guid? GetUserId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static bool IsAdmin(this ClaimsPrincipal user) => user.IsInRole(Roles.Admin);

    /// <summary>Darf Dokumente bearbeiten (Admin oder Benutzer; Leser nur lesend).</summary>
    public static bool IsEditor(this ClaimsPrincipal user) => user.IsInRole(Roles.Admin) || user.IsInRole(Roles.User);

    public static string DisplayName(this ClaimsPrincipal user) =>
        user.FindFirstValue("display_name") is { Length: > 0 } name ? name : user.Identity?.Name ?? "Unbekannt";
}

/// <summary>Ermittelt Benutzer und IP-Adresse für das Audit-Protokoll aus dem aktuellen HTTP-Kontext.</summary>
public sealed class HttpAuditActorAccessor(IHttpContextAccessor accessor) : IAuditActorAccessor
{
    public AuditActor Current
    {
        get
        {
            var context = accessor.HttpContext;
            if (context is null) return new AuditActor(null, "System", null);
            var user = context.User;
            var name = user.Identity?.IsAuthenticated == true ? user.Identity.Name : null;
            return new AuditActor(user.GetUserId(), name, context.Connection.RemoteIpAddress?.ToString());
        }
    }
}

/// <summary>Setzt restriktive Sicherheits-Header (CSP ohne Inline-Skripte, kein Framing durch Dritte, kein MIME-Sniffing).</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'self'";

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.TryAdd("Content-Security-Policy", ContentSecurityPolicy);
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Referrer-Policy", "same-origin");
            headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=(), payment=(), usb=()");
            headers.TryAdd("Cross-Origin-Opener-Policy", "same-origin");
            return Task.CompletedTask;
        });
        return next(context);
    }
}

/// <summary>Merkt sich, ob bereits ein Benutzer existiert (Ersteinrichtung abgeschlossen).</summary>
public sealed class SetupState(IDbContextFactory<DmsDbContext> dbFactory)
{
    private volatile bool _completed;

    public async ValueTask<bool> IsCompletedAsync(CancellationToken ct)
    {
        if (_completed) return true;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        _completed = await db.Users.AnyAsync(ct);
        return _completed;
    }

    public void MarkCompleted() => _completed = true;

    /// <summary>Serialisiert die Ersteinrichtung, damit nicht zwei Browser gleichzeitig einen Administrator anlegen.</summary>
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

/// <summary>Leitet alle Anfragen zur Ersteinrichtung um, solange noch kein Administrator angelegt wurde.</summary>
public sealed class SetupMiddleware(RequestDelegate next)
{
    private static readonly string[] Allowed = ["/setup", "/lib", "/css", "/js", "/img", "/health", "/favicon"];

    public async Task InvokeAsync(HttpContext context, SetupState state)
    {
        var path = context.Request.Path;
        if (Allowed.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)) || await state.IsCompletedAsync(context.RequestAborted))
        {
            await next(context);
            return;
        }

        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "Die Ersteinrichtung ist noch nicht abgeschlossen." });
            return;
        }

        context.Response.Redirect("/Setup");
    }
}

/// <summary>Prüft das Antiforgery-Token (Header „RequestVerificationToken“) bei schreibenden API-Aufrufen.</summary>
public sealed class ApiAntiforgeryFilter(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method))
        {
            try
            {
                await antiforgery.ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Problem("Sicherheitstoken ungültig oder abgelaufen. Bitte die Seite neu laden.", statusCode: StatusCodes.Status400BadRequest);
            }
        }
        return await next(context);
    }
}
