using Dms.Core.Domain;
using Dms.Infrastructure;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.IntegrationTests.Infrastructure;

/// <summary>
/// Vollständige Infrastruktur (wie im Worker) gegen eine eigene Testdatenbank und ein eigenes Datenverzeichnis.
/// Jobs werden nicht von Hintergrunddiensten, sondern deterministisch per <see cref="DrainAsync"/> abgearbeitet.
/// </summary>
public sealed class TestHost : IAsyncDisposable
{
    private const string WorkerId = "it-worker";
    private readonly PostgresFixture _fixture;
    private readonly ServiceProvider _services;

    private TestHost(PostgresFixture fixture, ServiceProvider services, string connectionString, string dataRoot, StubOllama ollama)
    {
        _fixture = fixture;
        _services = services;
        ConnectionString = connectionString;
        DataRoot = dataRoot;
        Ollama = ollama;
    }

    public string ConnectionString { get; }
    public string DataRoot { get; }
    public StubOllama Ollama { get; }
    public IServiceProvider Services => _services;

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    public static async Task<TestHost> StartAsync(PostgresFixture fixture, Action<DmsSettings>? configure = null)
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        var dataRoot = Directory.CreateTempSubdirectory("dms-it-").FullName;
        var ollama = new StubOllama();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(PostgresFixture.Settings(connectionString, dataRoot)).Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .AddDmsInfrastructure(configuration, "test");
        services.AddHttpClient(OllamaClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => ollama);
        var provider = services.BuildServiceProvider();
        var host = new TestHost(fixture, provider, connectionString, dataRoot, ollama);
        await host.Get<DbInitializer>().SeedAsync(CancellationToken.None);
        if (configure is not null) await host.Get<SettingsService>().UpdateAsync(configure);
        return host;
    }

    public async Task<DmsDbContext> DbAsync() => await Get<IDbContextFactory<DmsDbContext>>().CreateDbContextAsync();

    /// <summary>Lädt eine Datei wie über die Weboberfläche hoch (Import mit Upload-Priorität).</summary>
    public async Task<ImportOutcome> UploadAsync(string fileName, string content)
    {
        var temp = Path.Combine(DataRoot, "temp", $"upload-{Guid.NewGuid():N}{Path.GetExtension(fileName)}");
        await File.WriteAllTextAsync(temp, content);
        return await Get<DocumentImporter>().ImportUploadAsync(temp, fileName, null, CancellationToken.None);
    }

    /// <summary>Importiert eine Textdatei und arbeitet alle Folgejobs ab.</summary>
    public async Task<Guid> ImportAndProcessAsync(string fileName, string content)
    {
        var outcome = await UploadAsync(fileName, content);
        Assert.Equal(ImportOutcomeKind.Imported, outcome.Kind);
        await DrainAsync();
        return outcome.DocumentId!.Value;
    }

    /// <summary>Führt alle fälligen Jobs aller Lanes aus, bis keine mehr bereitstehen. Liefert die Ergebnisse in Ausführungsreihenfolge.</summary>
    public async Task<List<(JobType Type, JobOutcome Outcome)>> DrainAsync(int maxJobs = 200)
    {
        var queue = Get<JobQueue>();
        var executor = Get<JobExecutor>();
        var executed = new List<(JobType, JobOutcome)>();
        while (executed.Count < maxJobs)
        {
            var progressed = false;
            foreach (var lane in Enum.GetValues<JobLane>())
            {
                var job = await queue.ClaimAsync(lane, WorkerId);
                if (job is null) continue;
                executed.Add((job.Type, await executor.ExecuteAsync(job, WorkerId, CancellationToken.None)));
                progressed = true;
            }
            if (!progressed) return executed;
        }
        throw new InvalidOperationException($"Nach {maxJobs} Jobs stehen immer noch Jobs bereit.");
    }

    /// <summary>Macht verschobene oder auf Wiederholung wartende Jobs sofort fällig.</summary>
    public Task<int> MakeDelayedJobsDueAsync() => ExecuteAsync("UPDATE processing_jobs SET available_at = now() WHERE status = 0 AND available_at > now()");

    public async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await Get<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await Get<NpgsqlDataSource>().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    /// <summary>Simuliert Statuswechsel von Ollama (Caches leeren wie nach einer Einstellungsänderung).</summary>
    public void SetOllamaAvailable(bool available)
    {
        Ollama.Available = available;
        Get<OllamaClient>().InvalidateCaches();
        Get<ModelResolver>().Invalidate();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _fixture.DropDatabaseAsync(ConnectionString);
        try { Directory.Delete(DataRoot, recursive: true); }
        catch (IOException) { }
    }
}
