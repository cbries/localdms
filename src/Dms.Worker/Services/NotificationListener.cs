using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Npgsql;

namespace Dms.Worker.Services;

/// <summary>
/// Lauscht auf PostgreSQL-Benachrichtigungen (neue Jobs, geänderte Einstellungen) und weckt die zuständigen Dienste sofort.
/// Bei Verbindungsabbruch wird mit wachsendem Abstand neu verbunden; die Dispatcher fragen zusätzlich regelmäßig ab.
/// </summary>
public sealed class NotificationListener(
    NpgsqlDataSource dataSource,
    SettingsService settingsService,
    ModelResolver resolver,
    WorkerSignals signals,
    StartupGate gate,
    ILogger<NotificationListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
                connection.Notification += (_, e) => Handle(e.Channel, e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN {Channels.Jobs}; LISTEN {Channels.Settings};", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                if (delay > TimeSpan.FromSeconds(1)) logger.LogInformation("Benachrichtigungskanal wieder verbunden.");
                delay = TimeSpan.FromSeconds(1);
                // Während der Unterbrechung verpasste Benachrichtigungen ausgleichen.
                signals.WakeAllLanes();
                signals.Sources.Set();
                while (!stoppingToken.IsCancellationRequested)
                {
                    if (await connection.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken)) continue;
                    await using var ping = new NpgsqlCommand("SELECT 1", connection);
                    await ping.ExecuteScalarAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Benachrichtigungskanal unterbrochen: {Message}. Neuer Versuch in {Seconds} s.", ex.Message, delay.TotalSeconds);
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
            }
        }
    }

    private void Handle(string channel, string payload)
    {
        switch (channel)
        {
            case Channels.Jobs when int.TryParse(payload, out var lane) && Enum.IsDefined((JobLane)lane):
                signals.Lane((JobLane)lane).Set();
                break;
            case Channels.Jobs:
                signals.WakeAllLanes();
                break;
            case Channels.Settings:
                settingsService.Invalidate();
                resolver.Invalidate();
                signals.WakeAllLanes();
                signals.Sources.Set();
                if (payload != "sources") signals.Backlog.Set();
                logger.LogDebug("Einstellungen geändert ({Payload}) – Zwischenspeicher verworfen.", payload);
                break;
        }
    }
}
