using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Dms.IntegrationTests;

public sealed class DatabaseTests(PostgresFixture postgres)
{
    [Fact]
    public async Task MigrationsCreateExtensionsAndSeedCreatesSystemData()
    {
        await using var host = await TestHost.StartAsync(postgres);

        var extensions = await host.ScalarAsync<string>("SELECT string_agg(extname, ',' ORDER BY extname) FROM pg_extension");
        Assert.Contains("vector", extensions!.Split(','));
        Assert.Contains("pg_trgm", extensions.Split(','));
        Assert.Contains("unaccent", extensions.Split(','));

        await using var db = await host.DbAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.False(db.Database.HasPendingModelChanges(), "Modell und Migrationen weichen ab – bitte eine Migration erzeugen.");

        // Jeder im Modell definierte Index muss unter eigenem Namen in der Datenbank existieren (zwei Indizes mit gleichem
        // Namen werden von EF stillschweigend zu einem zusammengefasst).
        var modelIndexes = db.Model.GetEntityTypes().SelectMany(t => t.GetIndexes()).Select(i => i.GetDatabaseName()!).ToList();
        Assert.Equal(modelIndexes.Count, modelIndexes.Distinct(StringComparer.Ordinal).Count());
        var databaseIndexes = (await host.ScalarAsync<string>("SELECT string_agg(indexname, ',') FROM pg_indexes WHERE schemaname = 'public'"))!.Split(',');
        Assert.Empty(modelIndexes.Except(databaseIndexes, StringComparer.Ordinal));
        Assert.Contains("ix_document_identifiers_normalized_value_trgm", databaseIndexes);
        Assert.Equal(new[] { Roles.Admin, Roles.User, Roles.Reader }.Order(StringComparer.Ordinal),
            (await db.Roles.Select(r => r.Name!).ToListAsync(TestContext.Current.CancellationToken)).Order(StringComparer.Ordinal));
        Assert.Contains(await db.DocumentTypes.ToListAsync(TestContext.Current.CancellationToken), t => t.Key == "handwerkerrechnung");
        Assert.Contains(await db.Categories.ToListAsync(TestContext.Current.CancellationToken), c => c.Key == "rechnungen");

        var sources = await db.Sources.ToListAsync(TestContext.Current.CancellationToken);
        var inbox = Assert.Single(sources, s => s.Name == DbInitializer.InboxSourceName);
        Assert.Equal(Path.Combine(host.DataRoot, "inbox"), inbox.RootPath);
        Assert.True(Directory.Exists(Path.Combine(host.DataRoot, "originals")));

        // Seed ist idempotent (Neustart von Web und Worker).
        await host.Get<DbInitializer>().SeedAsync(TestContext.Current.CancellationToken);
        await using var again = await host.DbAsync();
        Assert.Equal(sources.Count, await again.Sources.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DocumentVersionTokenDetectsConcurrentChanges()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = (await host.UploadAsync("notiz.txt", "Eine kurze Notiz über den Gartenzaun und die Hecke.")).DocumentId!.Value;

        await using var first = await host.DbAsync();
        var document = await first.Documents.SingleAsync(d => d.Id == id, TestContext.Current.CancellationToken);
        await host.ExecuteAsync("UPDATE documents SET notes = 'parallel' WHERE id = @id", ("id", id));

        document.Title = "Geändert";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
