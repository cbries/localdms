using Dms.Core.Domain;
using Microsoft.Extensions.Configuration;

namespace Dms.Worker.Services;

/// <summary>
/// Eindeutige Kennung dieses Worker-Prozesses: „{Name}/{Zufall}“. Der Name ist stabil (Konfiguration „Worker:Name“, sonst Rechnername),
/// damit ein neu gestarteter Worker die unterbrochenen Jobs seines Vorgängers sofort wieder freigeben kann.
/// </summary>
public sealed class WorkerIdentity
{
    public WorkerIdentity(IConfiguration configuration)
    {
        var configured = configuration["Worker:Name"];
        Name = string.IsNullOrWhiteSpace(configured) ? Environment.MachineName : configured.Trim();
        if (Name.Length > 60) Name = Name[..60];
        WorkerId = $"{Name}/{Guid.NewGuid().ToString("N")[..8]}";
        HeartbeatFile = configuration["Worker:HeartbeatFile"] is { Length: > 0 } file ? file : "/tmp/dms-worker-heartbeat";
    }

    public string Name { get; }
    public string WorkerId { get; }
    public string Prefix => Name + "/";
    public string HeartbeatFile { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public string Version { get; } = typeof(WorkerIdentity).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
}

/// <summary>Wird geöffnet, sobald Datenbank und Schema bereit sind. Alle übrigen Dienste warten darauf.</summary>
public sealed class StartupGate
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsOpen => _ready.Task.IsCompletedSuccessfully;
    public void Open() => _ready.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);
}

/// <summary>Selbstzurücksetzendes Signal: mehrfaches Setzen vor dem Warten weckt genau einmal.</summary>
public sealed class AsyncSignal
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);
    private readonly Lock _lock = new();

    public void Set()
    {
        lock (_lock)
        {
            if (_semaphore.CurrentCount == 0) _semaphore.Release();
        }
    }

    /// <returns><c>true</c>, wenn das Signal gesetzt wurde; <c>false</c> bei Zeitablauf.</returns>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _semaphore.WaitAsync(timeout, ct);
}

/// <summary>Interne Weckrufe zwischen den Worker-Diensten (neue Jobs, geänderte Einstellungen/Quellen).</summary>
public sealed class WorkerSignals
{
    private readonly AsyncSignal[] _lanes = Enum.GetValues<JobLane>().Select(_ => new AsyncSignal()).ToArray();

    public AsyncSignal Lane(JobLane lane) => _lanes[(int)lane];
    public AsyncSignal Sources { get; } = new();

    /// <summary>Holt KI-/Embedding-Rückstände sofort nach (z. B. nach einem Modell-Download oder einer geänderten Modellauswahl).</summary>
    public AsyncSignal Backlog { get; } = new();

    public void WakeAllLanes()
    {
        foreach (var lane in _lanes) lane.Set();
    }
}
