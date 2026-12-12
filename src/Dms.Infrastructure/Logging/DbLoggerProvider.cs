using System.Threading.Channels;
using Dms.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Dms.Infrastructure.Logging;

/// <summary>
/// Schreibt Anwendungsprotokolle gebündelt in <c>processing_events</c> (sichtbar unter „Protokolle“ in der Oberfläche).
/// Übernommen werden Einträge der eigenen Kategorien und der Ausgaben externer Programme (<c>tool:…</c>) ab
/// <c>Information</c> sowie Warnungen/Fehler aller Kategorien.
/// Der Schreibvorgang ist asynchron und verwirft bei Überlast die ältesten Einträge, damit die Anwendung nie blockiert.
/// </summary>
[ProviderAlias("Database")]
public sealed class DbLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private const int BatchSize = 200;
    /// <summary>Kategorie-Präfix für Ausgaben externer Programme, z. B. <c>tool:ocrmypdf</c>.</summary>
    public const string ToolCategoryPrefix = "tool:";
    private readonly Channel<Entry> _channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(20_000)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    private readonly string _source;
    private readonly string? _connectionString;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _writer;
    private IExternalScopeProvider? _scopes;

    internal sealed record Entry(DateTimeOffset Timestamp, string Level, string Category, string Message, string? Exception, Guid? DocumentId, long? JobId);

    public DbLoggerProvider(IConfiguration configuration, string source)
    {
        _source = source;
        _connectionString = configuration.GetConnectionString("Dms");
        _writer = string.IsNullOrWhiteSpace(_connectionString) ? Task.CompletedTask : Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName) => new DbLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    internal static bool IsEnabled(string category, LogLevel level)
    {
        if (level == LogLevel.None) return false;
        if (category.StartsWith("Npgsql", StringComparison.Ordinal) || category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            return level >= LogLevel.Error && !category.Contains("Database.Command", StringComparison.Ordinal);
        // tool:* = Ausgaben externer Programme (ocrmypdf, tesseract, LibreOffice) für die Terminalansicht.
        if (category.StartsWith("Dms.", StringComparison.Ordinal) || category.StartsWith(ToolCategoryPrefix, StringComparison.Ordinal) || category == "Microsoft.Hosting.Lifetime")
            return level >= LogLevel.Information;
        return level >= LogLevel.Warning;
    }

    private void Enqueue(string category, LogLevel level, string message, Exception? exception)
    {
        if (string.IsNullOrWhiteSpace(_connectionString)) return;
        Guid? documentId = null;
        long? jobId = null;
        _scopes?.ForEachScope((scope, _) =>
        {
            if (scope is not IEnumerable<KeyValuePair<string, object?>> values) return;
            foreach (var (key, value) in values)
            {
                if (key == "DocumentId" && value is Guid g) documentId = g;
                else if (key == "JobId" && value is long l) jobId = l;
            }
        }, (object?)null);
        var text = Clean(message.Length > 4000 ? message[..4000] + " …" : message);
        var error = exception?.ToString();
        if (error is { Length: > 8000 }) error = error[..8000] + " …";
        if (error is not null) error = Clean(error);
        _channel.Writer.TryWrite(new Entry(DateTimeOffset.UtcNow, level.ToString(), category, text, error, documentId, jobId));
    }

    /// <summary>PostgreSQL-Text darf kein NUL-Zeichen enthalten.</summary>
    private static string Clean(string value) => value.Contains('\0', StringComparison.Ordinal) ? value.Replace("\0", string.Empty, StringComparison.Ordinal) : value;

    private enum FlushResult { Success, Transient, Permanent }

    private async Task WriteLoopAsync()
    {
        var batch = new List<Entry>(BatchSize);
        await using var dataSource = new NpgsqlDataSourceBuilder(_connectionString) { Name = "dms-logger" }.Build();
        var reader = _channel.Reader;
        var failures = 0;
        try
        {
            while (batch.Count > 0 || await reader.WaitToReadAsync(_stopping.Token))
            {
                // Kurze Sammelpause; nach Fehlern (DB nicht erreichbar, Tabelle vor der Migration noch nicht vorhanden) mit Backoff.
                var delay = failures == 0 ? 500 : Math.Min(30_000, 1000 << Math.Min(failures, 5));
                await Task.Delay(delay, _stopping.Token).ContinueWith(_ => { }, TaskScheduler.Default);
                if (_stopping.IsCancellationRequested) break;
                while (batch.Count < BatchSize && reader.TryRead(out var entry)) batch.Add(entry);
                switch (await FlushAsync(dataSource, batch))
                {
                    case FlushResult.Success:
                        if (failures > 0) Console.Error.WriteLine("[dms-logger] Datenbankprotokollierung läuft wieder.");
                        failures = 0;
                        break;
                    case FlushResult.Permanent:
                        failures = 0;
                        break;
                    default:
                        // Einträge bleiben im Puffer (begrenzt, älteste werden verworfen) und werden später geschrieben.
                        failures++;
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        while (reader.TryRead(out var entry)) batch.Add(entry);
        if (batch.Count > 0) await FlushAsync(dataSource, batch);
    }

    private async Task<FlushResult> FlushAsync(NpgsqlDataSource dataSource, List<Entry> batch)
    {
        if (batch.Count == 0) return FlushResult.Success;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var connection = await dataSource.OpenConnectionAsync(timeout.Token);
            await using (var importer = await connection.BeginBinaryImportAsync(
                "COPY processing_events (\"timestamp\", level, category, message, exception, document_id, job_id, source) FROM STDIN (FORMAT BINARY)", timeout.Token))
            {
                foreach (var e in batch)
                {
                    await importer.StartRowAsync(timeout.Token);
                    await importer.WriteAsync(e.Timestamp, NpgsqlDbType.TimestampTz, timeout.Token);
                    await importer.WriteAsync(e.Level, NpgsqlDbType.Text, timeout.Token);
                    await importer.WriteAsync(e.Category, NpgsqlDbType.Text, timeout.Token);
                    await importer.WriteAsync(e.Message, NpgsqlDbType.Text, timeout.Token);
                    if (e.Exception is null) await importer.WriteNullAsync(timeout.Token); else await importer.WriteAsync(e.Exception, NpgsqlDbType.Text, timeout.Token);
                    if (e.DocumentId is null) await importer.WriteNullAsync(timeout.Token); else await importer.WriteAsync(e.DocumentId.Value, NpgsqlDbType.Uuid, timeout.Token);
                    if (e.JobId is null) await importer.WriteNullAsync(timeout.Token); else await importer.WriteAsync(e.JobId.Value, NpgsqlDbType.Bigint, timeout.Token);
                    await importer.WriteAsync(_source, NpgsqlDbType.Text, timeout.Token);
                }
                await importer.CompleteAsync(timeout.Token);
            }
            await using (var notify = new NpgsqlCommand($"SELECT pg_notify('{Channels.Events}', @p)", connection))
            {
                notify.Parameters.AddWithValue("p", batch.Any(e => e.Level is "Warning" or "Error" or "Critical") ? "warning" : "log");
                await notify.ExecuteNonQueryAsync(timeout.Token);
            }
            batch.Clear();
            return FlushResult.Success;
        }
        catch (PostgresException ex) when (ex.SqlState.StartsWith("22", StringComparison.Ordinal) || ex.SqlState.StartsWith("23", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"[dms-logger] {batch.Count} Protokolleinträge verworfen: {ex.MessageText}");
            batch.Clear();
            return FlushResult.Permanent;
        }
        catch (Exception ex) when (ex is NpgsqlException or OperationCanceledException or InvalidOperationException or TimeoutException or IOException)
        {
            return FlushResult.Transient;
        }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _stopping.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            _writer.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
        _stopping.Dispose();
    }

    private sealed class DbLogger(DbLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => DbLoggerProvider.IsEnabled(category, logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Enqueue(category, logLevel, formatter(state, exception), exception);
        }
    }
}
