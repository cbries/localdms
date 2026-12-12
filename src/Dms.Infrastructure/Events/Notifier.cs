using System.Text.Json;
using Dms.Infrastructure.Jobs;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure.Events;

/// <summary>Änderung an einem Dokument (für Live-Aktualisierung der Oberfläche).</summary>
public sealed record DocumentChange(Guid Id, string Kind, int? Status = null);

/// <summary>Verteilt Ereignisse über PostgreSQL NOTIFY an Web und Worker (keine zusätzliche Infrastruktur nötig).</summary>
public sealed class Notifier(NpgsqlDataSource dataSource, ILogger<Notifier> logger)
{
    public async Task NotifyAsync(string channel, string payload, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var command = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
            command.Parameters.AddWithValue("channel", channel);
            // NOTIFY-Nutzlasten sind auf 8000 Byte begrenzt.
            command.Parameters.AddWithValue("payload", payload.Length > 7900 ? payload[..7900] : payload);
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            logger.LogDebug("NOTIFY {Channel} fehlgeschlagen: {Message}", channel, ex.Message);
        }
    }

    public Task DocumentChangedAsync(Guid documentId, string kind, int? status = null, CancellationToken ct = default) =>
        NotifyAsync(Channels.Documents, JsonSerializer.Serialize(new DocumentChange(documentId, kind, status), JsonSerializerOptions.Web), ct);

    public Task SettingsChangedAsync(CancellationToken ct = default) => NotifyAsync(Channels.Settings, "changed", ct);
}
