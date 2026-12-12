using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dms.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Dms.Infrastructure.Settings;

/// <summary>
/// Liefert die wirksamen Einstellungen (Standardwerte aus der Konfiguration + gespeicherte Abweichungen aus der Datenbank).
/// Es werden ausschließlich Abweichungen gespeichert, damit Änderungen an Umgebungsvariablen weiterhin greifen.
/// </summary>
public sealed class SettingsService(IDbContextFactory<DmsDbContext> dbFactory, IConfiguration configuration, TimeProvider time)
{
    public const string OverridesKey = "settings.overrides";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(5);

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private DmsSettings? _cached;
    private DateTimeOffset _cachedAt;

    /// <summary>Standardwerte ohne Datenbank-Abweichungen.</summary>
    public DmsSettings Defaults()
    {
        var settings = new DmsSettings();
        configuration.Bind(settings);
        return settings;
    }

    public async Task<DmsSettings> GetAsync(CancellationToken ct = default)
    {
        var cached = _cached;
        if (cached is not null && time.GetUtcNow() - _cachedAt < CacheDuration) return cached;

        await _lock.WaitAsync(ct);
        try
        {
            if (_cached is not null && time.GetUtcNow() - _cachedAt < CacheDuration) return _cached;
            var overrides = await LoadOverridesAsync(ct);
            _cached = Merge(Defaults(), overrides);
            _cachedAt = time.GetUtcNow();
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<JsonObject> LoadOverridesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == OverridesKey, ct);
        if (row is null) return [];
        try
        {
            return JsonNode.Parse(row.Value) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Speichert die übergebenen Einstellungen als Abweichung zu den Standardwerten.</summary>
    public async Task SaveAsync(DmsSettings settings, CancellationToken ct = default)
    {
        var defaults = ToNode(Defaults());
        var current = ToNode(settings);
        var diff = Diff(defaults, current) ?? [];
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == OverridesKey, ct);
        if (row is null)
        {
            row = new ApplicationSetting { Key = OverridesKey };
            db.Settings.Add(row);
        }
        row.Value = diff.ToJsonString();
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        Invalidate();
    }

    public async Task UpdateAsync(Action<DmsSettings> change, CancellationToken ct = default)
    {
        Invalidate();
        var settings = Clone(await GetAsync(ct));
        change(settings);
        await SaveAsync(settings, ct);
    }

    public async Task ResetAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Settings.Where(s => s.Key == OverridesKey).ExecuteDeleteAsync(ct);
        Invalidate();
    }

    public void Invalidate() => _cached = null;

    public static DmsSettings Clone(DmsSettings settings) =>
        JsonSerializer.Deserialize<DmsSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions)!;

    internal static DmsSettings Merge(DmsSettings defaults, JsonObject overrides)
    {
        var node = ToNode(defaults);
        MergeInto(node, overrides);
        return node.Deserialize<DmsSettings>(JsonOptions) ?? defaults;
    }

    private static JsonObject ToNode(DmsSettings settings) =>
        JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();

    private static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (value is JsonObject sourceObject && target[key] is JsonObject targetObject)
                MergeInto(targetObject, sourceObject);
            else
                target[key] = value?.DeepClone();
        }
    }

    internal static JsonObject? Diff(JsonObject defaults, JsonObject current)
    {
        var result = new JsonObject();
        foreach (var (key, value) in current)
        {
            var defaultValue = defaults[key];
            if (value is JsonObject currentObject && defaultValue is JsonObject defaultObject)
            {
                var nested = Diff(defaultObject, currentObject);
                if (nested is not null) result[key] = nested;
            }
            else if (!JsonNode.DeepEquals(value, defaultValue))
            {
                result[key] = value?.DeepClone();
            }
        }
        return result.Count == 0 ? null : result;
    }
}
