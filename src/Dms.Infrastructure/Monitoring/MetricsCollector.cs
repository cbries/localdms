using System.Diagnostics;
using System.Globalization;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dms.Infrastructure.Monitoring;

public sealed record DiskMetrics(string Name, string Path, long TotalBytes, long FreeBytes)
{
    public double UsedPercent => TotalBytes <= 0 ? 0 : Math.Round(100.0 * (TotalBytes - FreeBytes) / TotalBytes, 1);
}

public sealed record GpuMetrics(string Name, int? UtilizationPercent, long? MemoryUsedMb, long? MemoryTotalMb, double? TemperatureC);

public sealed record SystemMetrics(
    DateTimeOffset Timestamp,
    string Role,
    int CpuCount,
    double? CpuPercent,
    double? ProcessCpuPercent,
    double[]? LoadAverage,
    long? MemoryTotalBytes,
    long? MemoryAvailableBytes,
    long? ContainerMemoryBytes,
    long? ContainerMemoryLimitBytes,
    long ProcessMemoryBytes,
    IReadOnlyList<DiskMetrics> Disks,
    IReadOnlyList<GpuMetrics> Gpus,
    string? GpuNote,
    bool OllamaAvailable,
    IReadOnlyList<OllamaRunningModel> OllamaModels,
    QueueSnapshot? Queue);

/// <summary>
/// Sammelt Ressourcenmetriken ohne zusätzliche Agenten: /proc (CPU, RAM, Last), cgroup v2 (Containerlimits),
/// Datenträger der Datenverzeichnisse, nvidia-smi (falls vorhanden) und laufende Ollama-Modelle (inkl. VRAM-Belegung).
/// </summary>
public sealed class MetricsCollector(
    IOptions<StorageOptions> storage,
    OllamaClient ollama,
    JobQueue queue,
    ProcessRunner processes,
    TimeProvider time,
    ILogger<MetricsCollector> logger)
{
    private readonly Lock _gate = new();
    private (long Idle, long Total)? _lastCpu;
    private (TimeSpan Cpu, long Ticks)? _lastProcess;
    private DateTimeOffset _gpuRetryAt = DateTimeOffset.MinValue;
    private string? _gpuNote;

    public async Task<SystemMetrics> CollectAsync(string role, bool includeQueue, CancellationToken ct)
    {
        var (cpu, processCpu) = SampleCpu();
        var (memTotal, memAvailable) = ReadMemInfo();
        var gpus = await ReadGpusAsync(ct);
        IReadOnlyList<OllamaRunningModel> running = [];
        var ollamaAvailable = false;
        try
        {
            ollamaAvailable = await ollama.IsAvailableAsync(ct);
            if (ollamaAvailable) running = await ollama.ListRunningAsync(ct);
        }
        catch (Exception ex) when (ex is OllamaException or HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Laufende Ollama-Modelle konnten nicht ermittelt werden.");
        }
        QueueSnapshot? snapshot = null;
        if (includeQueue)
        {
            try
            {
                snapshot = await queue.GetSnapshotAsync(ct);
            }
            catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException)
            {
                logger.LogDebug(ex, "Warteschlangenstatus nicht verfügbar.");
            }
        }
        using var process = Process.GetCurrentProcess();
        return new SystemMetrics(time.GetUtcNow(), role, Environment.ProcessorCount, cpu, processCpu, ReadLoadAverage(), memTotal, memAvailable,
            ReadLong("/sys/fs/cgroup/memory.current"), ReadLong("/sys/fs/cgroup/memory.max"), process.WorkingSet64,
            ReadDisks(), gpus, gpus.Count == 0 ? _gpuNote : null, ollamaAvailable, running, snapshot);
    }

    private (double? Host, double? Process) SampleCpu()
    {
        double? host = null, own = null;
        try
        {
            var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
            if (line is not null)
            {
                var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(v => long.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                var idle = values[3] + (values.Length > 4 ? values[4] : 0);
                var total = values.Take(8).Sum();
                lock (_gate)
                {
                    if (_lastCpu is { } last && total > last.Total)
                        host = Math.Round(100.0 * (1 - (double)(idle - last.Idle) / (total - last.Total)), 1);
                    _lastCpu = (idle, total);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
        }
        using var process = Process.GetCurrentProcess();
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_lastProcess is { } last)
            {
                var elapsed = Stopwatch.GetElapsedTime(last.Ticks, now).TotalMilliseconds;
                if (elapsed > 0) own = Math.Round(100.0 * (process.TotalProcessorTime - last.Cpu).TotalMilliseconds / elapsed / Environment.ProcessorCount, 1);
            }
            _lastProcess = (process.TotalProcessorTime, now);
        }
        return (host, own);
    }

    private static (long? Total, long? Available) ReadMemInfo()
    {
        try
        {
            long? total = null, available = null;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) total = ParseKb(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = ParseKb(line);
            }
            return (total, available);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }

        static long? ParseKb(string line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null;
        }
    }

    private static double[]? ReadLoadAverage()
    {
        try
        {
            var parts = File.ReadAllText("/proc/loadavg").Split(' ');
            return parts.Take(3).Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    private static long? ReadLong(string path)
    {
        try
        {
            var text = File.ReadAllText(path).Trim();
            return long.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : null; // "max" = unbegrenzt
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private List<DiskMetrics> ReadDisks()
    {
        var options = storage.Value;
        var result = new List<DiskMetrics>();
        var seen = new HashSet<string>();
        foreach (var (name, path) in new[] { ("Daten", options.DataRoot), ("Originale", options.Originals), ("Quellen", options.Sources), ("Temporär", options.Temp) })
        {
            try
            {
                if (!Directory.Exists(path)) continue;
                var drive = new DriveInfo(path);
                var key = drive.RootDirectory.FullName + "|" + drive.TotalSize;
                if (!seen.Add(key)) continue;
                result.Add(new DiskMetrics(name, path, drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        return result;
    }

    private async Task<IReadOnlyList<GpuMetrics>> ReadGpusAsync(CancellationToken ct)
    {
        if (time.GetUtcNow() < _gpuRetryAt) return [];
        try
        {
            var result = await processes.RunAsync("nvidia-smi",
                ["--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu", "--format=csv,noheader,nounits"], TimeSpan.FromSeconds(5), ct);
            if (!result.Success)
            {
                _gpuNote = "nvidia-smi meldet einen Fehler: " + result.StandardError.Trim();
                _gpuRetryAt = time.GetUtcNow().AddMinutes(5);
                return [];
            }
            return result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line =>
            {
                var p = line.Split(',', StringSplitOptions.TrimEntries);
                return new GpuMetrics(p[0], Int(p, 1), Long(p, 2), Long(p, 3), Double(p, 4));
            }).ToList();
        }
        catch (ToolNotAvailableException)
        {
            _gpuNote = "Keine GPU-Messwerte: nvidia-smi ist in diesem Container nicht verfügbar. Die VRAM-Nutzung der Modelle zeigt Ollama an.";
            _gpuRetryAt = time.GetUtcNow().AddMinutes(30);
            return [];
        }

        static int? Int(string[] p, int i) => p.Length > i && int.TryParse(p[i], CultureInfo.InvariantCulture, out var v) ? v : null;
        static long? Long(string[] p, int i) => p.Length > i && long.TryParse(p[i], CultureInfo.InvariantCulture, out var v) ? v : null;
        static double? Double(string[] p, int i) => p.Length > i && double.TryParse(p[i], CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
