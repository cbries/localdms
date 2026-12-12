using System.Threading.RateLimiting;
using Dms.Core.Security;
using Dms.Infrastructure;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Dms.Web.Api;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Configuration.AddDmsDefaults();
builder.Logging.AddDmsDatabaseLogging(builder.Configuration, "web");

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IAuditActorAccessor, HttpAuditActorAccessor>();
builder.Services.AddDmsInfrastructure(builder.Configuration, "web");

builder.Services.AddIdentity<AppUser, AppRole>(options =>
    {
        options.Password.RequiredLength = 10;
        options.Password.RequiredUniqueChars = 4;
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        options.Lockout.AllowedForNewUsers = true;
        options.User.RequireUniqueEmail = false;
        options.SignIn.RequireConfirmedAccount = false;
    })
    .AddEntityFrameworkStores<DmsDbContext>()
    .AddDefaultTokenProviders()
    .AddClaimsPrincipalFactory<DmsClaimsPrincipalFactory>()
    .AddErrorDescriber<GermanIdentityErrorDescriber>();

builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromMinutes(2));
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "dms.auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.SlidingExpiration = true;
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.Events.OnRedirectToLogin = context => ApiAwareRedirect(context.HttpContext, context.RedirectUri, StatusCodes.Status401Unauthorized);
    options.Events.OnRedirectToAccessDenied = context => ApiAwareRedirect(context.HttpContext, context.RedirectUri, StatusCodes.Status403Forbidden);
});

builder.Services.AddDataProtection()
    // Technische Kennung aus Kompatibilitätsgründen stabil halten; sie ist kein sichtbarer Produktname.
    .SetApplicationName("LocalDMS")
    .PersistKeysToDbContext<DmsDbContext>();

builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Roles.EditorsPolicy, policy => policy.RequireRole(Roles.Admin, Roles.User))
    .AddPolicy(Roles.AdminPolicy, policy => policy.RequireRole(Roles.Admin));

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.Name = "dms.af";
    options.Cookie.SameSite = SameSiteMode.Strict;
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var path = context.Request.Path;
        var setup = path.StartsWithSegments("/Setup", StringComparison.OrdinalIgnoreCase);
        // Anmeldung und Einrichtung inkl. Prüfung des Einrichtungscodes per Link (GET /Setup?token=…).
        var sensitive = HttpMethods.IsPost(context.Request.Method)
            ? setup || path.StartsWithSegments("/Account/Login", StringComparison.OrdinalIgnoreCase)
            : setup && context.Request.Query.ContainsKey("token");
        if (!sensitive) return RateLimitPartition.GetNoLimiter("none");
        return RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AllowAnonymousToPage("/Setup");
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Error");
    options.Conventions.AuthorizeFolder("/Settings", Roles.AdminPolicy);
    options.Conventions.AuthorizeFolder("/Catalog", Roles.EditorsPolicy);
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

builder.Services.AddSingleton<SetupState>();
builder.Services.AddSingleton<SetupToken>();
builder.Services.AddSingleton<MonitorService>();
builder.Services.AddSingleton<FileResponder>();
builder.Services.AddSingleton<UploadService>();
builder.Services.AddSingleton<ModelPullManager>();
builder.Services.AddSingleton<LiveEventHub>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveEventHub>());
builder.Services.AddHealthChecks();

var trustForwardedHeaders = builder.Configuration.GetValue("Web:TrustForwardedHeaders", false);
var trustedProxies = TrustedNetworks.Parse(builder.Configuration["Web:TrustedProxies"]);
IReadOnlyList<System.Net.IPNetwork> proxyNetworks = [];
if (trustForwardedHeaders)
{
    proxyNetworks = trustedProxies.Configured
        ? trustedProxies.Networks
        : TrustedNetworks.LocalNetworks(includeInterfaces: Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true");
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var network in proxyNetworks) options.KnownIPNetworks.Add(network);
    });
}

var app = builder.Build();

var migrateOnly = args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase);
if (migrateOnly || app.Configuration.GetValue("Database:AutoMigrate", true))
{
    var initializer = app.Services.GetRequiredService<DbInitializer>();
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    await initializer.WaitForDatabaseAsync(lifetime.ApplicationStopping);
    await initializer.MigrateAsync(lifetime.ApplicationStopping);
    app.Services.GetRequiredService<FileStore>().EnsureDirectories();
    await initializer.SeedAsync(lifetime.ApplicationStopping);
    if (migrateOnly)
    {
        app.Logger.LogInformation("Datenbankmigration abgeschlossen (--migrate-only).");
        return;
    }
}

await app.Services.GetRequiredService<SetupToken>()
    .InitializeAsync(app.Services.GetRequiredService<SetupState>(), app.Lifetime.ApplicationStopping);

if (trustForwardedHeaders)
{
    foreach (var entry in trustedProxies.Invalid)
        app.Logger.LogWarning("Ungültiger Eintrag in Web:TrustedProxies (DMS_TRUSTED_PROXIES) wird ignoriert: {Entry}", entry);
    app.Logger.LogInformation("Weitergeleitete Header (X-Forwarded-*) werden nur von diesen Adressen ausgewertet: {Networks}",
        string.Join(", ", proxyNetworks));
    app.UseForwardedHeaders();
}
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}
app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        var path = context.Context.Request.Path;
        context.Context.Response.Headers.CacheControl = path.StartsWithSegments("/lib") ? "public, max-age=86400" : "no-cache";
    },
});
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<SetupMiddleware>();
app.UseAuthorization();

app.MapHealthChecks("/health").AllowAnonymous().DisableRateLimiting();
app.MapRazorPages();
app.MapDmsApi();

app.Run();

static Task ApiAwareRedirect(HttpContext context, string redirectUri, int apiStatusCode)
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = apiStatusCode;
        return Task.CompletedTask;
    }
    context.Response.Redirect(redirectUri);
    return Task.CompletedTask;
}

public partial class Program;
