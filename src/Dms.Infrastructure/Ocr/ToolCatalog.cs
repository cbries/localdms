using Dms.Infrastructure.Processing;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Ocr;

public sealed record ToolInfo(string Name, bool Available, string? Version, string? Details = null);

public sealed record ToolSet(ToolInfo OcrMyPdf, ToolInfo Tesseract, IReadOnlyList<string> TesseractLanguages, ToolInfo Pdftoppm, ToolInfo LibreOffice,
    string? LibreOfficeBinary, string OcrMyPdfHelp)
{
    public IEnumerable<ToolInfo> All => [OcrMyPdf, Tesseract, Pdftoppm, LibreOffice];
    public bool HasOsd => TesseractLanguages.Contains("osd");

    /// <summary>Prüft anhand von "ocrmypdf --help", ob die installierte Version eine Option kennt.</summary>
    public bool OcrMyPdfSupports(string option) => OcrMyPdfHelp.Contains(option, StringComparison.Ordinal);
}

/// <summary>Ermittelt verfügbare externe Werkzeuge und deren Versionen (Ergebnis wird zwischengespeichert).</summary>
public sealed class ToolCatalog(ProcessRunner runner, ILogger<ToolCatalog> logger)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ToolSet? _cached;
    private DateTimeOffset _cachedAt;

    public async Task<ToolSet> GetAsync(CancellationToken ct = default)
    {
        if (_cached is not null && DateTimeOffset.UtcNow - _cachedAt < CacheDuration) return _cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_cached is not null && DateTimeOffset.UtcNow - _cachedAt < CacheDuration) return _cached;
            var ocrmypdf = await ProbeAsync("ocrmypdf", "--version", ct);
            var tesseract = await ProbeAsync("tesseract", "--version", ct);
            var languages = tesseract.Available ? await ListLanguagesAsync(ct) : [];
            var pdftoppm = await ProbeAsync("pdftoppm", "-v", ct);
            var soffice = await ProbeAsync("soffice", "--version", ct);
            string? binary = soffice.Available ? "soffice" : null;
            if (!soffice.Available)
            {
                soffice = await ProbeAsync("libreoffice", "--version", ct);
                binary = soffice.Available ? "libreoffice" : null;
            }
            var help = string.Empty;
            if (ocrmypdf.Available)
            {
                var helpResult = await runner.RunAsync("ocrmypdf", ["--help"], TimeSpan.FromSeconds(30), ct);
                help = helpResult.StandardOutput + helpResult.StandardError;
            }
            _cached = new ToolSet(ocrmypdf, tesseract with { Details = string.Join(", ", languages) }, languages, pdftoppm,
                soffice with { Name = "LibreOffice" }, binary, help);
            _cachedAt = DateTimeOffset.UtcNow;
            logger.LogInformation("Werkzeuge: {Tools}", string.Join("; ", _cached.All.Select(t => $"{t.Name} {(t.Available ? t.Version : "nicht verfügbar")}")));
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Invalidate() => _cached = null;

    private async Task<ToolInfo> ProbeAsync(string tool, string argument, CancellationToken ct)
    {
        var version = await runner.TryGetVersionAsync(tool, argument, ct);
        return new ToolInfo(tool, version is not null, version);
    }

    private async Task<IReadOnlyList<string>> ListLanguagesAsync(CancellationToken ct)
    {
        try
        {
            var result = await runner.RunAsync("tesseract", ["--list-langs"], TimeSpan.FromSeconds(15), ct);
            return (result.StandardOutput + "\n" + result.StandardError)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.Contains(' ') && !l.EndsWith(':') && l.Length is >= 3 and <= 20)
                .Distinct()
                .ToList();
        }
        catch (ToolNotAvailableException)
        {
            return [];
        }
    }
}
