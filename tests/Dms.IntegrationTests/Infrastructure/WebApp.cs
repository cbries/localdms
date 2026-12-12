using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dms.IntegrationTests.Infrastructure;

/// <summary>Startet die echte Web-Anwendung (Program.cs) in-memory gegen eine eigene Testdatenbank.</summary>
public sealed partial class WebApp : IAsyncDisposable
{
    public const string Password = "Sehr-geheimes-Passwort-2024";

    private readonly PostgresFixture _fixture;
    private readonly Factory _factory;

    private WebApp(PostgresFixture fixture, Factory factory, string connectionString, string dataRoot)
    {
        _fixture = fixture;
        _factory = factory;
        ConnectionString = connectionString;
        DataRoot = dataRoot;
    }

    public string ConnectionString { get; }
    public string DataRoot { get; }
    public StubOllama Ollama => _factory.Ollama;
    public IServiceProvider Services => _factory.Services;

    public static async Task<WebApp> StartAsync(PostgresFixture fixture)
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        var dataRoot = Directory.CreateTempSubdirectory("dms-web-it-").FullName;
        var app = new WebApp(fixture, new Factory(connectionString, dataRoot), connectionString, dataRoot);
        _ = app._factory.Server; // startet den Host: Migration, Grunddaten, Datenverzeichnisse
        return app;
    }

    public HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public async Task CreateUserAsync(string userName, string role)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = userName, DisplayName = userName, Theme = "system" };
        var result = await users.CreateAsync(user, Password);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
    }

    public async Task<HttpClient> SignInAsync(string userName, string password = Password)
    {
        var client = Client();
        var response = await PostFormAsync(client, "/Account/Login", [new("Input.UserName", userName), new("Input.Password", password)]);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    public async Task<DmsDbContext> DbAsync() => await Services.GetRequiredService<IDbContextFactory<DmsDbContext>>().CreateDbContextAsync();

    /// <summary>Einrichtungscode der laufenden Anwendung (vor der Ersteinrichtung).</summary>
    public string SetupCode => Services.GetRequiredService<SetupToken>().Current() ?? throw new InvalidOperationException("Die Einrichtung ist bereits abgeschlossen.");

    /// <summary>Lädt das Formular (für Antiforgery-Cookie und -Token; optional von <paramref name="formPath"/>) und sendet es an <paramref name="path"/>.</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, List<KeyValuePair<string, string>> fields, string? formPath = null)
    {
        var html = await client.GetStringAsync(formPath ?? path);
        var token = FormToken().Match(html);
        Assert.True(token.Success, $"Kein Antiforgery-Token auf {formPath ?? path} gefunden.");
        fields.Add(new("__RequestVerificationToken", WebUtility.HtmlDecode(token.Groups[1].Value)));
        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    /// <summary>Token für API-Aufrufe aus dem Meta-Tag der Oberfläche (wie <c>core.js</c>).</summary>
    public static async Task<string> ApiTokenAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/");
        var token = MetaToken().Match(html);
        Assert.True(token.Success, "Kein Meta-Tag request-verification-token gefunden.");
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    public static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string fileName, byte[] content, string? token)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "files", fileName);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        if (token is not null) request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _fixture.DropDatabaseAsync(ConnectionString);
        try { Directory.Delete(DataRoot, recursive: true); }
        catch (IOException) { }
    }

    [GeneratedRegex("<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex FormToken();

    [GeneratedRegex("<meta name=\"request-verification-token\" content=\"([^\"]+)\"")]
    private static partial Regex MetaToken();

    private sealed class Factory(string connectionString, string dataRoot) : WebApplicationFactory<Program>
    {
        public StubOllama Ollama { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Eigene Umgebung: appsettings.Development.json (lokale Entwicklungsdatenbank) wird so nie geladen.
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in PostgresFixture.Settings(connectionString, dataRoot)) builder.UseSetting(key, value);
            builder.UseSetting("Logging:LogLevel:Default", "Warning");
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(OllamaClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Ollama));
        }
    }
}
