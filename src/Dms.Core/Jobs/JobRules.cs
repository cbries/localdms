using Dms.Core.Domain;

namespace Dms.Core.Jobs;

/// <summary>Zustandsübergänge, Wiederholungs- und Zeitlimitregeln der Verarbeitungsjobs.</summary>
public static class JobRules
{
    private static readonly Dictionary<JobStatus, JobStatus[]> Transitions = new()
    {
        [JobStatus.Pending] = [JobStatus.Running, JobStatus.Cancelled],
        [JobStatus.Running] = [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Pending, JobStatus.Cancelled],
        [JobStatus.Failed] = [JobStatus.Pending, JobStatus.Cancelled],
        [JobStatus.Cancelled] = [JobStatus.Pending],
        [JobStatus.Succeeded] = [JobStatus.Pending],
    };

    public static bool CanTransition(JobStatus from, JobStatus to) => Transitions.TryGetValue(from, out var targets) && targets.Contains(to);

    /// <summary>Exponentieller Backoff: 30 s, 2 min, 8 min, … begrenzt auf 2 Stunden.</summary>
    public static TimeSpan RetryDelay(int attempt, TimeSpan? baseDelay = null)
    {
        var start = baseDelay ?? TimeSpan.FromSeconds(30);
        var factor = Math.Pow(4, Math.Max(0, attempt - 1));
        var delay = TimeSpan.FromSeconds(Math.Min(start.TotalSeconds * factor, TimeSpan.FromHours(2).TotalSeconds));
        return delay;
    }

    public static int DefaultMaxAttempts(JobType type) => type switch
    {
        JobType.ScanSource => 1,
        JobType.Classify or JobType.Embed => 4,
        _ => 3,
    };

    public static TimeSpan DefaultTimeout(JobType type) => type switch
    {
        JobType.ScanSource => TimeSpan.FromHours(6),
        JobType.Import => TimeSpan.FromMinutes(10),
        JobType.Extract => TimeSpan.FromMinutes(45),
        JobType.Thumbnail => TimeSpan.FromMinutes(3),
        JobType.Classify => TimeSpan.FromMinutes(15),
        JobType.Embed => TimeSpan.FromMinutes(20),
        _ => TimeSpan.FromMinutes(10),
    };

    /// <summary>
    /// Zeitlimit eines Jobs: der feste Standard, mindestens aber die Zeit, die die eingestellten Einzel-Zeitlimits den
    /// Aufrufen des Jobs zugestehen. Wer die Zeitlimits je KI-Anfrage oder je OCR-Dokument für langsame Hardware erhöht,
    /// soll nicht am festen Job-Limit scheitern.
    /// </summary>
    /// <param name="aiRequestTimeout">Zeitlimit je KI-Anfrage.</param>
    /// <param name="ocrTimeout">Zeitlimit je OCR-Dokument.</param>
    /// <param name="classifyRequests">Modellanfragen, die eine Klassifizierung höchstens in voller Länge brauchen darf.</param>
    public static TimeSpan Timeout(JobType type, TimeSpan aiRequestTimeout, TimeSpan ocrTimeout, int classifyRequests = 3)
    {
        var budget = type switch
        {
            JobType.Classify => aiRequestTimeout * Math.Max(1, classifyRequests),
            JobType.Embed => aiRequestTimeout * 2,
            JobType.Extract => ocrTimeout + TimeSpan.FromMinutes(15),
            _ => TimeSpan.Zero,
        };
        var limit = DefaultTimeout(type);
        return budget > limit ? budget : limit;
    }

    public static string DisplayName(JobType type) => type switch
    {
        JobType.ScanSource => "Quelle scannen",
        JobType.Import => "Import",
        JobType.Extract => "Text & OCR",
        JobType.Thumbnail => "Vorschaubild",
        JobType.Classify => "KI-Analyse",
        JobType.Embed => "Embeddings",
        _ => type.ToString(),
    };

    public static string DisplayName(JobStatus status) => status switch
    {
        JobStatus.Pending => "Wartend",
        JobStatus.Running => "Laufend",
        JobStatus.Succeeded => "Erfolgreich",
        JobStatus.Failed => "Fehlgeschlagen",
        JobStatus.Cancelled => "Abgebrochen",
        _ => status.ToString(),
    };

    /// <summary>Eindeutiger Schlüssel, um doppelte aktive Jobs für dasselbe Ziel zu verhindern.</summary>
    public static string DedupKey(JobType type, Guid? documentId, Guid? sourceId, string? path = null) =>
        type switch
        {
            JobType.ScanSource => $"scan:{sourceId}",
            JobType.Import => $"import:{sourceId}:{path}",
            _ => $"{type.ToString().ToLowerInvariant()}:{documentId}",
        };
}
