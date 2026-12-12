namespace Dms.Infrastructure.Jobs;

/// <summary>PostgreSQL LISTEN/NOTIFY-Kanäle für Live-Aktualisierungen zwischen Worker und Web.</summary>
public static class Channels
{
    public const string Jobs = "dms_jobs";
    public const string Events = "dms_events";
    public const string Documents = "dms_documents";
    public const string Settings = "dms_settings";
}
