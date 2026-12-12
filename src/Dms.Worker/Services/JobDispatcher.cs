using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;

namespace Dms.Worker.Services;

/// <summary>
/// Je Verarbeitungsspur (Datei-I/O, OCR, KI) eine Schleife, die Jobs bis zur eingestellten Parallelität aus der Warteschlange holt.
/// Geweckt wird über NOTIFY, Job-Ende oder spätestens nach <see cref="PollInterval"/>. Beim Beenden werden laufende Jobs
/// abgebrochen und vom <see cref="JobExecutor"/> zur Fortsetzung wieder freigegeben.
/// </summary>
public sealed class JobDispatcher(
    JobQueue queue,
    JobExecutor executor,
    SettingsService settingsService,
    OllamaClient ollama,
    WorkerIdentity identity,
    WorkerSignals signals,
    StartupGate gate,
    ILogger<JobDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        await Task.WhenAll(Enum.GetValues<JobLane>().Select(lane => Task.Run(() => RunLaneAsync(lane, stoppingToken), CancellationToken.None)));
    }

    internal static int LimitFor(DmsSettings settings, JobLane lane)
    {
        if (settings.Processing.Paused) return 0;
        return lane switch
        {
            JobLane.Io => Math.Clamp(settings.Processing.IoConcurrency, 1, SettingLimits.LaneConcurrencyMax),
            JobLane.Ocr => Math.Clamp(settings.Processing.OcrConcurrency, 1, SettingLimits.LaneConcurrencyMax),
            JobLane.Ai => Math.Clamp(settings.Processing.AiConcurrency, 1, SettingLimits.AiConcurrencyMax),
            _ => 1,
        };
    }

    private async Task RunLaneAsync(JobLane lane, CancellationToken stoppingToken)
    {
        var running = new List<Task>();
        var signal = signals.Lane(lane);
        string? blockedReason = null;
        var errorDelay = TimeSpan.FromSeconds(2);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                running.RemoveAll(t => t.IsCompleted);
                var settings = await settingsService.GetAsync(stoppingToken);
                var limit = LimitFor(settings, lane);
                var reason = settings.Processing.Paused ? "Verarbeitung pausiert" : null;
                // Bei abgeschalteter KI trotzdem abholen, damit die Jobs sofort als „deaktiviert“ abgeschlossen werden.
                if (lane == JobLane.Ai && limit > 0 && settings.Ai.Enabled && !await ollama.IsAvailableAsync(stoppingToken))
                {
                    limit = 0;
                    reason = "Ollama nicht erreichbar";
                }
                if (reason != blockedReason)
                {
                    if (reason is not null) logger.LogInformation("Spur {Lane} wartet: {Reason}.", lane, reason);
                    else if (blockedReason is not null) logger.LogInformation("Spur {Lane} verarbeitet wieder.", lane);
                    blockedReason = reason;
                }

                while (running.Count < limit && !stoppingToken.IsCancellationRequested)
                {
                    var job = await queue.ClaimAsync(lane, identity.WorkerId, stoppingToken);
                    if (job is null) break;
                    running.Add(RunJobAsync(job, signal, stoppingToken));
                }
                errorDelay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Spur {Lane}: Jobs konnten nicht abgeholt werden ({Message}). Neuer Versuch in {Seconds} s.", lane, ex.Message, errorDelay.TotalSeconds);
                try { await Task.Delay(errorDelay, stoppingToken); }
                catch (OperationCanceledException) { break; }
                errorDelay = TimeSpan.FromSeconds(Math.Min(60, errorDelay.TotalSeconds * 2));
                continue;
            }

            try { await signal.WaitAsync(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        if (running.Count > 0)
        {
            logger.LogInformation("Spur {Lane}: warte auf {Count} laufende Job(s) …", lane, running.Count(t => !t.IsCompleted));
            await Task.WhenAll(running);
        }
    }

    private async Task RunJobAsync(ProcessingJob job, AsyncSignal signal, CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await executor.ExecuteAsync(job, identity.WorkerId, stoppingToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unerwarteter Fehler bei Job {JobId} ({Type}).", job.Id, job.Type);
        }
        finally
        {
            signal.Set();
        }
    }
}
