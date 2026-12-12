using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Processing;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Duration, bool TimedOut)
{
    public bool Success => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Startet externe Werkzeuge (OCRmyPDF, Tesseract, pdftoppm, LibreOffice) ohne Shell mit Argumentliste,
/// Zeitlimit, Abbruch und Protokollierung der Ausgabe.
/// </summary>
public sealed class ProcessRunner(ILogger<ProcessRunner> logger)
{
    private const int MaxCapturedChars = 256 * 1024;

    public async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        string? workingDirectory = null,
        IDictionary<string, string>? environment = null,
        Action<string>? onStandardError = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
        if (environment is not null)
            foreach (var (key, value) in environment) psi.Environment[key] = value;

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Append(stdout, e.Data);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            Append(stderr, e.Data);
            onStandardError?.Invoke(e.Data);
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ToolNotAvailableException(fileName, ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            TryKill(process);
            if (!timedOut) throw;
            logger.LogWarning("{Tool} wurde nach {Seconds:n0} s abgebrochen (Zeitlimit).", Path.GetFileName(fileName), timeout.TotalSeconds);
        }

        stopwatch.Stop();
        return new ProcessResult(timedOut ? -1 : process.ExitCode, stdout.ToString(), stderr.ToString(), stopwatch.Elapsed, timedOut);
    }

    /// <summary>Prüft, ob ein Werkzeug installiert ist, und liefert die erste Zeile der Versionsausgabe.</summary>
    public async Task<string?> TryGetVersionAsync(string fileName, string versionArgument, CancellationToken ct)
    {
        try
        {
            var result = await RunAsync(fileName, [versionArgument], TimeSpan.FromSeconds(15), ct);
            var text = string.IsNullOrWhiteSpace(result.StandardOutput) ? result.StandardError : result.StandardOutput;
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return result.TimedOut ? null : line ?? string.Empty;
        }
        catch (ToolNotAvailableException)
        {
            return null;
        }
    }

    private static void Append(StringBuilder builder, string? line)
    {
        if (line is null) return;
        lock (builder)
        {
            if (builder.Length < MaxCapturedChars) builder.AppendLine(line);
        }
    }

    private void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(ex, "Prozess konnte nicht beendet werden.");
        }
    }
}

public sealed class ToolNotAvailableException(string tool, Exception inner)
    : Exception($"Das Werkzeug '{Path.GetFileName(tool)}' ist nicht installiert oder nicht ausführbar.", inner)
{
    public string Tool { get; } = tool;
}
