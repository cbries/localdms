using System.Text.Json;
using Dms.Infrastructure.Monitoring;
using Dms.Infrastructure.Ocr;
using Npgsql;
using NpgsqlTypes;

namespace Dms.Worker.Services;

/// <summary>
/// Veröffentlicht alle 5 Sekunden Ressourcen- und Warteschlangenmetriken in <c>worker_status</c> (Anzeige im Monitoring)
/// und aktualisiert die Heartbeat-Datei für den Docker-Healthcheck.
/// </summary>
public sealed class MetricsPublisher(
    NpgsqlDataSource dataSource,
    MetricsCollector collector,
    ToolCatalog tools,
    WorkerIdentity identity,
    StartupGate gate,
    ILogger<MetricsPublisher> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var failures = 0;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await PublishAsync(stoppingToken);
                TouchHeartbeat();
                if (failures > 0) logger.LogInformation("Statusmeldung wieder erfolgreich.");
                failures = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (failures++ % 12 == 0) logger.LogWarning("Status konnte nicht veröffentlicht werden: {Message}", ex.Message);
            }
        }
        while (await NextAsync(timer, stoppingToken));
    }

    private static async Task<bool> NextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var metrics = await collector.CollectAsync("worker", includeQueue: true, ct);
        var toolSet = await tools.GetAsync(ct);
        var capabilities = new
        {
            ocrMyPdf = toolSet.OcrMyPdf.Available ? toolSet.OcrMyPdf.Version ?? "ja" : null,
            tesseract = toolSet.Tesseract.Available ? toolSet.Tesseract.Version ?? "ja" : null,
            tesseractLanguages = toolSet.TesseractLanguages,
            pdftoppm = toolSet.Pdftoppm.Available,
            libreOffice = toolSet.LibreOffice.Available ? toolSet.LibreOffice.Version ?? "ja" : null,
            osd = toolSet.HasOsd,
        };

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO worker_status (worker_id, host_name, started_at, heartbeat_at, version, metrics, capabilities)
            VALUES (@id, @host, @started, now(), @version, @metrics, @capabilities)
            ON CONFLICT (worker_id) DO UPDATE SET heartbeat_at = now(), version = EXCLUDED.version,
                metrics = EXCLUDED.metrics, capabilities = EXCLUDED.capabilities
            """, connection);
        command.Parameters.AddWithValue("id", identity.WorkerId);
        command.Parameters.AddWithValue("host", identity.Name);
        command.Parameters.AddWithValue("started", identity.StartedAt);
        command.Parameters.AddWithValue("version", identity.Version);
        command.Parameters.AddWithValue("metrics", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(metrics, JsonOptions));
        command.Parameters.AddWithValue("capabilities", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(capabilities, JsonOptions));
        await command.ExecuteNonQueryAsync(ct);
    }

    private void TouchHeartbeat()
    {
        try
        {
            File.WriteAllText(identity.HeartbeatFile, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Heartbeat-Datei {File} nicht schreibbar: {Message}", identity.HeartbeatFile, ex.Message);
        }
    }
}
