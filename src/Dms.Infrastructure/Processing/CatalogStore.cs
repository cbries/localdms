using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Dms.Infrastructure.Processing;

/// <summary>Legt Absender und Tags nebenläufigkeitssicher an (eindeutiger Namensschlüssel, ON CONFLICT DO NOTHING).</summary>
public static class CatalogStore
{
    public static async Task<Correspondent?> GetOrCreateCorrespondentAsync(DmsDbContext db, string? name, CancellationToken ct)
    {
        name = TextNormalizer.Truncate(name?.Trim(), 200, string.Empty);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var key = TextNormalizer.NameKey(name);
        if (key.Length == 0) return null;
        if (key.Length > 200) key = key[..200];
        var existing = await db.Correspondents.FirstOrDefaultAsync(c => c.NameKey == key, ct);
        if (existing is not null) return existing;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO correspondents (id, name, name_key, created_at) VALUES ({Guid.CreateVersion7()}, {name}, {key}, now()) ON CONFLICT (name_key) DO NOTHING", ct);
        return await db.Correspondents.FirstAsync(c => c.NameKey == key, ct);
    }

    public static async Task<Tag?> GetOrCreateTagAsync(DmsDbContext db, string? name, CancellationToken ct)
    {
        name = TextNormalizer.Truncate(name?.Trim(), 60, string.Empty);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var key = TextNormalizer.NameKey(name);
        if (key.Length == 0) return null;
        if (key.Length > 60) key = key[..60];
        var existing = await db.Tags.FirstOrDefaultAsync(t => t.NameKey == key, ct);
        if (existing is not null) return existing;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO tags (id, name, name_key, color, created_at) VALUES ({Guid.CreateVersion7()}, {name}, {key}, {"#64748b"}, now()) ON CONFLICT (name_key) DO NOTHING", ct);
        return await db.Tags.FirstAsync(t => t.NameKey == key, ct);
    }
}
