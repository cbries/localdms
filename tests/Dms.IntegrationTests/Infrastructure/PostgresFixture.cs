using Dms.Infrastructure;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Dms.IntegrationTests.Infrastructure.PostgresFixture))]

namespace Dms.IntegrationTests.Infrastructure;

/// <summary>
/// Stellt allen Integrationstests einen PostgreSQL-Server mit pgvector bereit: per Testcontainers (Docker) oder eine
/// vorhandene Instanz über <c>DMS_TEST_CONNECTION</c> (Benutzer mit CREATEDB-Recht). Die Migrationen laufen einmal
/// in eine Vorlagendatenbank; jeder Test erhält eine eigene Kopie und ist damit isoliert und parallel ausführbar.
/// Ohne Docker werden die Tests übersprungen – außer <c>DMS_TEST_REQUIRE_DB=1</c> ist gesetzt (z. B. in CI).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string Image = "pgvector/pgvector:pg17";
    private const string TemplateName = "dms_it_template";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly HashSet<string> _databases = [];
    private PostgreSqlContainer? _container;
    private string _adminConnection = string.Empty;

    /// <summary>Grund, warum keine Datenbank bereitsteht (Tests werden dann übersprungen).</summary>
    public string? Unavailable { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            var external = Environment.GetEnvironmentVariable("DMS_TEST_CONNECTION");
            if (!string.IsNullOrWhiteSpace(external))
            {
                _adminConnection = external;
            }
            else
            {
                _container = new PostgreSqlBuilder(Image)
                    .WithCommand("-c", "max_connections=300", "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off")
                    .Build();
                await _container.StartAsync();
                _adminConnection = _container.GetConnectionString();
            }
            await CreateTemplateAsync();
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("DMS_TEST_REQUIRE_DB") != "1")
        {
            Unavailable = $"Keine Test-Datenbank verfügbar (Docker oder DMS_TEST_CONNECTION nötig): {ex.GetBaseException().Message}";
        }
    }

    /// <summary>Legt eine frische, migrierte Datenbank an und liefert deren Verbindungszeichenfolge.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        if (Unavailable is not null) Assert.Skip(Unavailable);
        var name = "dms_it_" + Guid.NewGuid().ToString("N")[..16];
        // CREATE DATABASE … TEMPLATE verlangt, dass niemand mit der Vorlage verbunden ist – daher serialisiert.
        await _lock.WaitAsync();
        try
        {
            await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE {TemplateName}");
            _databases.Add(name);
        }
        finally
        {
            _lock.Release();
        }
        return ConnectionFor(name);
    }

    public async Task DropDatabaseAsync(string connectionString)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        if (name is null) return;
        await _lock.WaitAsync();
        try
        {
            if (!_databases.Remove(name)) return;
        }
        finally
        {
            _lock.Release();
        }
        try
        {
            await ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
        catch (NpgsqlException)
        {
            // Aufräumen ist best effort; der Container wird am Ende ohnehin entfernt.
        }
    }

    /// <summary>Konfiguration wie im Betrieb (Standardwerte + Verbindung + Datenverzeichnis); Ollama zeigt auf den Stub.</summary>
    public static Dictionary<string, string?> Settings(string connectionString, string dataRoot) =>
        new(DmsConfigurationDefaults.Values(), StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:Dms"] = connectionString,
            ["Storage:DataRoot"] = dataRoot,
            ["Ollama:BaseUrl"] = StubOllama.BaseUrl,
        };

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            return;
        }
        if (_adminConnection.Length == 0) return;
        foreach (var name in _databases.Append(TemplateName).ToList())
        {
            try { await ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)"); }
            catch (NpgsqlException) { }
        }
    }

    private async Task CreateTemplateAsync()
    {
        await ExecuteAsync($"DROP DATABASE IF EXISTS {TemplateName} WITH (FORCE)");
        await ExecuteAsync($"CREATE DATABASE {TemplateName}");
        var dataRoot = Directory.CreateTempSubdirectory("dms-it-template-").FullName;
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings(ConnectionFor(TemplateName), dataRoot)).Build();
            await using var services = new ServiceCollection().AddLogging().AddDmsInfrastructure(configuration, "test").BuildServiceProvider();
            // Nur das Schema: Grunddaten enthalten absolute Pfade und werden je Test mit dessen Datenverzeichnis angelegt.
            await services.GetRequiredService<DbInitializer>().MigrateAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
        // Offene Verbindungen zur Vorlage würden CREATE DATABASE … TEMPLATE blockieren.
        NpgsqlConnection.ClearAllPools();
    }

    private string ConnectionFor(string database) =>
        new NpgsqlConnectionStringBuilder(_adminConnection) { Database = database, MaxPoolSize = 20, IncludeErrorDetail = true }.ConnectionString;

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_adminConnection) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
