using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;

namespace Dms.Infrastructure.Jobs;

/// <summary>Verarbeitet einen Job-Typ. Ausnahmen steuern das Ergebnis: <see cref="DeferJobException"/> verschiebt,
/// <see cref="PermanentJobException"/> beendet ohne Wiederholung, alle anderen führen zu einem erneuten Versuch.</summary>
public interface IJobHandler
{
    JobType Type { get; }

    Task HandleAsync(JobExecutionContext context, CancellationToken ct);

    /// <summary>Wird aufgerufen, wenn der Job endgültig fehlgeschlagen ist (keine weiteren Versuche).</summary>
    Task OnFailedAsync(JobExecutionContext context, string error, CancellationToken ct) => Task.CompletedTask;
}

public sealed class JobExecutionContext(ProcessingJob job, string workerId, DmsSettings settings, JobQueue queue, Action? requestCancel = null)
{
    private DateTimeOffset _lastReport = DateTimeOffset.MinValue;

    public ProcessingJob Job => job;
    public JobPayload Payload { get; } = JobPayload.Parse(job.Payload);
    public DmsSettings Settings => settings;
    public string WorkerId => workerId;
    public bool Force => Payload.Force == true;

    public Guid DocumentId => job.DocumentId ?? throw new PermanentJobException("Job ohne Dokument-ID.");

    /// <summary>Fortschritt melden (gedrosselt auf eine Meldung pro Sekunde).</summary>
    public async Task ReportAsync(string message, int? percent = null, CancellationToken ct = default)
    {
        if (DateTimeOffset.UtcNow - _lastReport < TimeSpan.FromSeconds(1) && percent is not 100) return;
        _lastReport = DateTimeOffset.UtcNow;
        if (await queue.HeartbeatAsync(job.Id, workerId, message, percent, ct)) requestCancel?.Invoke();
    }
}

public sealed class PermanentJobException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class DeferJobException(TimeSpan delay, string reason) : Exception(reason)
{
    public TimeSpan Delay { get; } = delay;
}
