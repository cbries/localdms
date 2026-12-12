using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Dms.Worker.Services;

/// <summary>
/// Startreihenfolge: Datenbank erreichbar → Schema aktuell (die Web-Anwendung migriert) → unterbrochene Jobs freigeben → Freigabe.
/// </summary>
public sealed class BootstrapService(
    DbInitializer initializer,
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    ToolCatalog tools,
    FileStore store,
    NpgsqlDataSource dataSource,
    WorkerIdentity identity,
    StartupGate gate,
    ILogger<BootstrapService> logger) : BackgroundService
{
    /// <summary>Ein Worker gleichen Namens gilt als aktiv, wenn sein letzter Heartbeat jünger ist.</summary>
    private static readonly TimeSpan PeerAliveWindow = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker {WorkerId} startet (Version {Version}).", identity.WorkerId, identity.Version);
        await initializer.WaitForDatabaseAsync(stoppingToken);
        await initializer.WaitForMigrationsAsync(stoppingToken);
        // Typen der Erweiterungen (z. B. vector) neu laden, falls die Migration erst nach dem Verbindungsaufbau lief.
        await using (var connection = await dataSource.OpenConnectionAsync(stoppingToken))
            await connection.ReloadTypesAsync(stoppingToken);
        store.EnsureDirectories();

        await using (var db = await dbFactory.CreateDbContextAsync(stoppingToken))
        {
            var aliveSince = DateTimeOffset.UtcNow - PeerAliveWindow;
            var peerAlive = await db.WorkerStatuses.AnyAsync(w => w.WorkerId.StartsWith(identity.Prefix) && w.WorkerId != identity.WorkerId
                                                                   && w.HeartbeatAt > aliveSince, stoppingToken);
            // Ohne aktiven Namensvetter stammen laufende Jobs mit diesem Präfix von einem abgebrochenen Vorgänger.
            var recovered = peerAlive
                ? await queue.RecoverExpiredLeasesAsync(ct: stoppingToken)
                : await queue.RecoverExpiredLeasesAsync(identity.Prefix, identity.WorkerId, stoppingToken);
            if (recovered > 0) logger.LogInformation("{Count} unterbrochene Job(s) eines vorherigen Laufs werden fortgesetzt.", recovered);

            var stale = DateTimeOffset.UtcNow.AddDays(-1);
            await db.WorkerStatuses.Where(w => w.HeartbeatAt < stale).ExecuteDeleteAsync(stoppingToken);
        }

        var toolSet = await tools.GetAsync(stoppingToken);
        foreach (var tool in toolSet.All)
        {
            if (tool.Available) logger.LogInformation("Werkzeug {Tool}: {Version}", tool.Name, tool.Version ?? "verfügbar");
            else logger.LogWarning("Werkzeug {Tool} ist nicht verfügbar{Details}.", tool.Name, tool.Details is null ? string.Empty : $" ({tool.Details})");
        }
        if (toolSet.TesseractLanguages.Count > 0)
            logger.LogInformation("Tesseract-Sprachen: {Languages}", string.Join(", ", toolSet.TesseractLanguages));

        gate.Open();
        logger.LogInformation("Worker {WorkerId} ist bereit.", identity.WorkerId);
    }
}
