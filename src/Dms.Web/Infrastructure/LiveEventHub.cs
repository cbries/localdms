using System.Text.Json;
using System.Threading.Channels;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using DbChannels = Dms.Infrastructure.Jobs.Channels;

namespace Dms.Web.Infrastructure;

[Flags]
public enum LiveTopics
{
    None = 0,
    Status = 1,
    Logs = 2,
    Documents = 4,
    All = Status | Logs | Documents,
}

public sealed record LiveMessage(string Event, string Data, long? Id = null);

public sealed record LogLine(long Id, DateTimeOffset Ts, string Level, string Category, string Message, string? Exception, Guid? DocumentId, long? JobId, string? Source);

/// <summary>Ein Abonnent des Live-Streams (eine offene SSE-Verbindung).</summary>
public sealed class LiveSubscription : IDisposable
{
    private readonly LiveEventHub _hub;

    internal LiveSubscription(LiveEventHub hub, LiveTopics topics)
    {
        _hub = hub;
        Topics = topics;
        Channel = System.Threading.Channels.Channel.CreateBounded<LiveMessage>(new BoundedChannelOptions(2000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
    }

    public LiveTopics Topics { get; }
    public Channel<LiveMessage> Channel { get; }

    public void Dispose() => _hub.Unsubscribe(this);
}

/// <summary>
/// Verteilt Live-Ereignisse an verbundene Browser: lauscht per PostgreSQL LISTEN auf Log-, Dokument-, Job- und
/// Einstellungsänderungen, lädt neue Logzeilen gebündelt nach und erzeugt regelmäßig Status-Schnappschüsse –
/// aber nur, solange tatsächlich jemand zusieht.
/// </summary>
public sealed class LiveEventHub(
    NpgsqlDataSource dataSource,
    IDbContextFactory<DmsDbContext> dbFactory,
    MonitorService monitor,
    SettingsService settingsService,
    ModelResolver resolver,
    OllamaClient ollama,
    EmbeddingService embeddings,
    ILogger<LiveEventHub> logger) : BackgroundService
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LogBatchDelay = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private readonly List<LiveSubscription> _subscribers = [];
    private readonly SemaphoreSlim _logSignal = new(0, 1);
    private volatile bool _statusDirty;
    private long _lastLogId = -1;

    public int SubscriberCount
    {
        get { lock (_gate) return _subscribers.Count; }
    }

    public LiveSubscription Subscribe(LiveTopics topics)
    {
        var subscription = new LiveSubscription(this, topics);
        lock (_gate) _subscribers.Add(subscription);
        _statusDirty = true;
        return subscription;
    }

    internal void Unsubscribe(LiveSubscription subscription)
    {
        lock (_gate) _subscribers.Remove(subscription);
        subscription.Channel.Writer.TryComplete();
    }

    public void Publish(LiveTopics topic, LiveMessage message)
    {
        LiveSubscription[] targets;
        lock (_gate) targets = _subscribers.Where(s => s.Topics.HasFlag(topic)).ToArray();
        foreach (var target in targets) target.Channel.Writer.TryWrite(message);
    }

    private bool HasSubscribers(LiveTopics topic)
    {
        lock (_gate) return _subscribers.Any(s => s.Topics.HasFlag(topic));
    }

    /// <summary>Lädt Logzeilen ab einer ID (für den Verlauf und das Wiederaufsetzen nach Verbindungsabbrüchen).</summary>
    public async Task<IReadOnlyList<LogLine>> LoadLogsAfterAsync(long afterId, int limit, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().Where(e => e.Id > afterId).OrderBy(e => e.Id).Take(limit)
            .Select(e => new LogLine(e.Id, e.Timestamp, e.Level, e.Category, e.Message, e.Exception, e.DocumentId, e.JobId, e.Source))
            .ToListAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var listener = ListenLoopAsync(stoppingToken);
        var logs = LogLoopAsync(stoppingToken);
        var status = StatusLoopAsync(stoppingToken);
        await Task.WhenAll(listener, logs, status);
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(ct);
                connection.Notification += (_, e) => Handle(e.Channel, e.Payload);
                await using (var listen = new NpgsqlCommand(
                    $"LISTEN {DbChannels.Events}; LISTEN {DbChannels.Documents}; LISTEN {DbChannels.Jobs}; LISTEN {DbChannels.Settings};", connection))
                {
                    await listen.ExecuteNonQueryAsync(ct);
                }
                delay = TimeSpan.FromSeconds(1);
                SignalLogs();
                while (!ct.IsCancellationRequested)
                    await connection.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Live-Verbindung zur Datenbank unterbrochen – neuer Versuch in {Delay}.", delay);
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
            }
        }
    }

    private void Handle(string channel, string payload)
    {
        switch (channel)
        {
            case DbChannels.Events:
                SignalLogs();
                break;
            case DbChannels.Documents:
                _statusDirty = true;
                Publish(LiveTopics.Documents, new LiveMessage("document", string.IsNullOrWhiteSpace(payload) ? "{}" : payload));
                break;
            case DbChannels.Jobs:
                _statusDirty = true;
                break;
            case DbChannels.Settings:
                settingsService.Invalidate();
                resolver.Invalidate();
                ollama.InvalidateCaches();
                embeddings.Invalidate();
                _statusDirty = true;
                Publish(LiveTopics.Status, new LiveMessage("settings", JsonSerializer.Serialize(payload, JsonOptions)));
                break;
        }
    }

    private void SignalLogs()
    {
        if (_logSignal.CurrentCount == 0)
        {
            try { _logSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    private async Task LogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Fallback-Polling alle 5 s, falls eine Benachrichtigung verloren ging.
                await _logSignal.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (_lastLogId < 0)
                {
                    await using var db = await dbFactory.CreateDbContextAsync(ct);
                    _lastLogId = await db.Events.MaxAsync(e => (long?)e.Id, ct) ?? 0;
                    continue;
                }
                if (!HasSubscribers(LiveTopics.Logs)) continue;
                await Task.Delay(LogBatchDelay, ct);

                while (!ct.IsCancellationRequested)
                {
                    var lines = await LoadLogsAfterAsync(_lastLogId, 500, ct);
                    if (lines.Count == 0) break;
                    _lastLogId = lines[^1].Id;
                    Publish(LiveTopics.Logs, new LiveMessage("logs", JsonSerializer.Serialize(lines, JsonOptions), _lastLogId));
                    if (lines.Count < 500) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Neue Logzeilen konnten nicht geladen werden.");
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task StatusLoopAsync(CancellationToken ct)
    {
        var last = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                if (!HasSubscribers(LiveTopics.Status)) continue;
                var now = DateTimeOffset.UtcNow;
                var due = now - last >= StatusInterval || (_statusDirty && now - last >= TimeSpan.FromSeconds(1));
                if (!due) continue;
                _statusDirty = false;
                last = now;
                var status = await monitor.GetStatusAsync(ct);
                Publish(LiveTopics.Status, new LiveMessage("status", JsonSerializer.Serialize(status, JsonOptions)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Status-Schnappschuss fehlgeschlagen.");
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }
}
