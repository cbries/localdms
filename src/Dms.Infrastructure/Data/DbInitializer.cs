using Dms.Core.Domain;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Dms.Infrastructure.Data;

/// <summary>
/// Datenbankmigration und Grunddaten. Die Weboberfläche migriert beim Start (geschützt durch eine Advisory-Lock),
/// der Worker wartet, bis das Schema aktuell ist. Grunddaten werden nur ergänzt, nie überschrieben.
/// </summary>
public sealed class DbInitializer(
    IDbContextFactory<DmsDbContext> dbFactory,
    NpgsqlDataSource dataSource,
    FileStore store,
    IOptions<StorageOptions> storage,
    TimeProvider time,
    ILogger<DbInitializer> logger)
{
    public const string InboxSourceName = "Eingang";
    public const string MigrationsHistoryTable = "__ef_migrations_history";
    private const long MigrationLockId = 0x0D45_2026;

    public async Task WaitForDatabaseAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !ct.IsCancellationRequested)
            {
                attempt++;
                if (attempt == 1 || attempt % 10 == 0)
                    logger.LogWarning("Datenbank noch nicht erreichbar ({Message}) – neuer Versuch in 2 s.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), time, ct);
            }
        }
    }

    public async Task MigrateAsync(CancellationToken ct)
    {
        await WaitForDatabaseAsync(ct);
        await using var lockConnection = await dataSource.OpenConnectionAsync(ct);
        await using (var acquire = new NpgsqlCommand($"SELECT pg_advisory_lock({MigrationLockId})", lockConnection))
            await acquire.ExecuteNonQueryAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Leere Datenbank: Verlaufstabelle vorab anlegen – sonst protokolliert EF beim ersten Start
            // einen (harmlosen, aber verunsichernden) Fehler beim Lesen der noch fehlenden Tabelle.
            await db.GetService<IHistoryRepository>().CreateIfNotExistsAsync(ct);
            var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
            if (pending.Count > 0)
            {
                logger.LogInformation("Wende {Count} Datenbankmigration(en) an: {Migrations}", pending.Count, string.Join(", ", pending));
                db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
                await db.Database.MigrateAsync(ct);
                logger.LogInformation("Datenbankschema ist aktuell.");
            }
        }
        finally
        {
            await using var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({MigrationLockId})", lockConnection);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
        // Erweiterungstypen (vector) sind erst nach der Migration bekannt.
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
            await connection.ReloadTypesAsync(ct);
    }

    /// <summary>Worker: wartet, bis die Weboberfläche alle Migrationen angewendet hat.</summary>
    public async Task WaitForMigrationsAsync(CancellationToken ct)
    {
        await WaitForDatabaseAsync(ct);
        var logged = false;
        while (true)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                // Erst über den Katalog prüfen: EF liest sonst die noch fehlende Tabelle und protokolliert Fehler.
                var pending = await HistoryTableExistsAsync(ct)
                    ? (await db.Database.GetPendingMigrationsAsync(ct)).ToList()
                    : db.Database.GetMigrations().ToList();
                if (pending.Count == 0) return;
                if (!logged)
                {
                    logger.LogInformation("Warte auf Datenbankmigrationen ({Migrations}) – diese führt der Web-Dienst beim Start aus.", string.Join(", ", pending));
                    logged = true;
                }
            }
            catch (NpgsqlException ex)
            {
                logger.LogDebug(ex, "Migrationsstatus nicht lesbar.");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), time, ct);
        }
    }

    private async Task<bool> HistoryTableExistsAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
        command.Parameters.AddWithValue("table", MigrationsHistoryTable);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        store.EnsureDirectories();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        foreach (var role in Roles.All)
        {
            var normalized = role.ToUpperInvariant();
            if (!await db.Roles.AnyAsync(r => r.NormalizedName == normalized, ct))
                db.Roles.Add(new AppRole(role) { NormalizedName = normalized, ConcurrencyStamp = Guid.NewGuid().ToString() });
        }

        var typeKeys = await db.DocumentTypes.Select(t => t.Key).ToListAsync(ct);
        var order = 0;
        foreach (var entry in Catalog.DocumentTypes)
        {
            order += 10;
            if (typeKeys.Contains(entry.Key)) continue;
            db.DocumentTypes.Add(new DocumentType { Key = entry.Key, Name = entry.Name, Icon = entry.Icon, Color = entry.Color, Description = entry.Description, SortOrder = order });
        }

        var categoryKeys = await db.Categories.Select(c => c.Key).ToListAsync(ct);
        order = 0;
        foreach (var entry in Catalog.Categories)
        {
            order += 10;
            if (categoryKeys.Contains(entry.Key)) continue;
            db.Categories.Add(new Category { Key = entry.Key, Name = entry.Name, Icon = entry.Icon, Color = entry.Color, Description = entry.Description, SortOrder = order });
        }

        if (!await db.Sources.AnyAsync(s => s.IsSystem && s.Kind == SourceKind.Managed, ct))
        {
            db.Sources.Add(new DocumentSource
            {
                Name = DocumentImporter.UploadSourceName, Kind = SourceKind.Managed, RootPath = store.AreaRoot(FileStore.OriginalsArea), IsSystem = true,
                WatchChanges = false, Recursive = false, ScanIntervalMinutes = 0, Status = SourceStatus.Online,
            });
        }

        var inbox = storage.Value.Inbox;
        if (!await db.Sources.AnyAsync(s => s.IsSystem && s.Kind == SourceKind.Inbox, ct))
        {
            db.Sources.Add(new DocumentSource
            {
                Name = InboxSourceName, Kind = SourceKind.Inbox, RootPath = inbox, IsSystem = true, Recursive = true, WatchChanges = true,
                ScanIntervalMinutes = 5, AfterImport = InboxAfterImport.Keep, Status = SourceStatus.Unknown,
            });
        }

        var added = db.ChangeTracker.Entries().Count(e => e.State == EntityState.Added);
        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Grunddaten ergänzt ({Count} Einträge).", added);
        }
    }
}
