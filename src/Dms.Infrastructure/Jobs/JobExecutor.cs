using System.Diagnostics;
using Dms.Core.Domain;
using Dms.Core.Jobs;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Jobs;

public enum JobOutcome { Succeeded, Retrying, Failed, Deferred, Cancelled }

/// <summary>
/// Führt einen geclaimten Job aus: Heartbeat (Lease-Verlängerung), Zeitlimit, kooperativer Abbruch und eine eindeutige
/// Zuordnung von Ausnahmen zu Erfolg, Wiederholung, Verschiebung oder endgültigem Fehlschlag.
/// </summary>
public sealed class JobExecutor(IEnumerable<IJobHandler> handlers, JobQueue queue, SettingsService settingsService, ILogger<JobExecutor> logger)
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    private readonly Dictionary<JobType, IJobHandler> _handlers = handlers.ToDictionary(h => h.Type);

    public async Task<JobOutcome> ExecuteAsync(ProcessingJob job, string workerId, CancellationToken stoppingToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["JobId"] = job.Id, ["DocumentId"] = job.DocumentId });
        var watch = Stopwatch.StartNew();
        if (!_handlers.TryGetValue(job.Type, out var handler))
        {
            await queue.FailAsync(job, workerId, $"Kein Handler für {job.Type}.", permanent: true, 0, CancellationToken.None);
            return JobOutcome.Failed;
        }

        var settings = await settingsService.GetAsync(stoppingToken);
        var timeLimit = TimeLimit(job.Type, settings);
        using var timeout = new CancellationTokenSource(timeLimit);
        using var cancel = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timeout.Token, cancel.Token);
        var cancelRequested = false;
        void RequestCancel()
        {
            cancelRequested = true;
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        var context = new JobExecutionContext(job, workerId, settings, queue, RequestCancel);

        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = RunHeartbeatAsync(job.Id, workerId, RequestCancel, heartbeatStop.Token);
        try
        {
            logger.LogDebug("{Job} gestartet (Versuch {Attempt}/{Max}).", JobRules.DisplayName(job.Type), job.Attempts, job.MaxAttempts);
            await handler.HandleAsync(context, linked.Token);
            await StopAsync(heartbeatStop, heartbeat);
            await queue.CompleteAsync(job.Id, workerId, Elapsed(watch), CancellationToken.None);
            logger.LogDebug("{Job} abgeschlossen ({Duration} ms).", JobRules.DisplayName(job.Type), watch.ElapsedMilliseconds);
            return JobOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (cancelRequested)
        {
            await StopAsync(heartbeatStop, heartbeat);
            await queue.MarkCancelledAsync(job.Id, workerId, CancellationToken.None);
            logger.LogInformation("{Job} wurde abgebrochen.", JobRules.DisplayName(job.Type));
            return JobOutcome.Cancelled;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await StopAsync(heartbeatStop, heartbeat);
            await queue.DeferAsync(job.Id, workerId, TimeSpan.FromSeconds(5), "Worker wurde beendet – Job wird fortgesetzt.", CancellationToken.None);
            return JobOutcome.Deferred;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await StopAsync(heartbeatStop, heartbeat);
            return await FailAsync(handler, context, job, workerId, $"Zeitüberschreitung nach {timeLimit.TotalMinutes:0} Minuten.", false, watch);
        }
        catch (DeferJobException ex)
        {
            await StopAsync(heartbeatStop, heartbeat);
            await queue.DeferAsync(job.Id, workerId, ex.Delay, ex.Message, CancellationToken.None);
            logger.LogDebug("{Job} verschoben um {Delay}: {Reason}", JobRules.DisplayName(job.Type), ex.Delay, ex.Message);
            return JobOutcome.Deferred;
        }
        catch (Exception ex) when (ex is PermanentJobException or DocumentProcessingException)
        {
            await StopAsync(heartbeatStop, heartbeat);
            return await FailAsync(handler, context, job, workerId, ex.Message, true, watch);
        }
        catch (Exception ex)
        {
            await StopAsync(heartbeatStop, heartbeat);
            logger.LogError(ex, "{Job} fehlgeschlagen: {Message}", JobRules.DisplayName(job.Type), ex.Message);
            return await FailAsync(handler, context, job, workerId, ex.Message, false, watch);
        }
    }

    /// <summary>
    /// Job-Zeitlimit aus den aktuellen Einstellungen. Eine Klassifizierung darf Analyse, Feldextraktion und einen
    /// Korrekturversuch in voller Länge brauchen, dazu je eine Anfrage pro Seite, die das Bildmodell nachliest.
    /// </summary>
    internal static TimeSpan TimeLimit(JobType type, DmsSettings settings)
    {
        var visionPages = settings.Ai.VisionTranscription
            ? Math.Clamp(settings.Ai.MaxVisionPages, SettingLimits.MaxVisionPagesMin, SettingLimits.MaxVisionPagesMax)
            : 0;
        return JobRules.Timeout(type,
            TimeSpan.FromSeconds(Math.Max(10, settings.Ollama.RequestTimeoutSeconds)),
            TimeSpan.FromSeconds(Math.Max(60, settings.Ocr.TimeoutSeconds)),
            3 + visionPages);
    }

    private async Task<JobOutcome> FailAsync(IJobHandler handler, JobExecutionContext context, ProcessingJob job, string workerId, string error,
        bool permanent, Stopwatch watch)
    {
        var willRetry = await queue.FailAsync(job, workerId, error, permanent, Elapsed(watch), CancellationToken.None);
        if (willRetry) return JobOutcome.Retrying;
        logger.LogError("{Job} endgültig fehlgeschlagen: {Error}", JobRules.DisplayName(job.Type), error);
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await handler.OnFailedAsync(context, error, cleanup.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Fehlerbehandlung für Job {JobId} ist fehlgeschlagen.", job.Id);
        }
        return JobOutcome.Failed;
    }

    private async Task RunHeartbeatAsync(long jobId, string workerId, Action requestCancel, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(HeartbeatInterval, ct);
                try
                {
                    if (await queue.HeartbeatAsync(jobId, workerId, ct: ct)) requestCancel();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug("Heartbeat für Job {JobId} fehlgeschlagen: {Message}", jobId, ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task StopAsync(CancellationTokenSource stop, Task heartbeat)
    {
        await stop.CancelAsync();
        await heartbeat;
    }

    private static int Elapsed(Stopwatch watch) => (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
}
