using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Processing;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Extraction;

/// <summary>Konvertiert Office-Dateien headless nach PDF (für Vorschau und alte Formate wie DOC/XLS/PPT/RTF).</summary>
public sealed class LibreOfficeConverter(ProcessRunner runner, ToolCatalog toolCatalog, ILoggerFactory loggerFactory)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private readonly ILogger _toolLog = loggerFactory.CreateLogger("tool:libreoffice");

    public async Task<bool> IsAvailableAsync(CancellationToken ct) => (await toolCatalog.GetAsync(ct)).LibreOfficeBinary is not null;

    /// <summary>Liefert den Pfad des erzeugten PDF im Arbeitsverzeichnis oder null, wenn LibreOffice fehlt.</summary>
    public async Task<string?> ConvertToPdfAsync(string input, string workDir, CancellationToken ct)
    {
        var tools = await toolCatalog.GetAsync(ct);
        if (tools.LibreOfficeBinary is null) return null;

        // Eigene Kopie mit neutralem Namen: vermeidet Sonderzeichenprobleme und Schreibzugriffe auf das Original.
        var inputCopy = Path.Combine(workDir, "lo-input" + Path.GetExtension(input).ToLowerInvariant());
        File.Copy(input, inputCopy, overwrite: true);
        var outDir = Path.Combine(workDir, "lo-out");
        Directory.CreateDirectory(outDir);
        var profile = Path.Combine(workDir, "lo-profile");

        string[] args =
        [
            "--headless", "--norestore", "--nolockcheck", "--nodefault", "--nofirststartwizard",
            $"-env:UserInstallation={new Uri(profile + "/").AbsoluteUri}",
            "--convert-to", "pdf", "--outdir", outDir, inputCopy,
        ];
        _toolLog.LogInformation("soffice --convert-to pdf {File}", Path.GetFileName(input));
        var result = await runner.RunAsync(tools.LibreOfficeBinary, args, Timeout, ct, workDir,
            new Dictionary<string, string> { ["HOME"] = workDir, ["SAL_USE_VCLPLUGIN"] = "svp" },
            line => { if (!string.IsNullOrWhiteSpace(line)) _toolLog.LogDebug("{Line}", line.Trim()); });

        var pdf = Path.Combine(outDir, "lo-input.pdf");
        if (File.Exists(pdf) && new FileInfo(pdf).Length > 0) return pdf;
        throw new DocumentProcessingException(
            result.TimedOut ? "LibreOffice-Konvertierung hat das Zeitlimit überschritten." : $"LibreOffice konnte die Datei nicht konvertieren (Exit-Code {result.ExitCode}).",
            DocumentProcessingException.Corrupt);
    }
}
