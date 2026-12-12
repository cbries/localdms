using Dms.Infrastructure.Processing;

namespace Dms.Infrastructure.Ocr;

/// <summary>Rendert Seiten eines PDF als PNG (Vorschaubilder, Seitenbilder für Vision-Modelle).</summary>
public sealed class ThumbnailService(ProcessRunner runner)
{
    public const int ThumbnailSize = 480;

    /// <summary>Rendert eine Seite; <paramref name="scaleTo"/> begrenzt die längere Kante in Pixeln.</summary>
    public async Task<string?> RenderPageAsync(string pdf, int page, int scaleTo, string outputPrefix, CancellationToken ct)
    {
        var result = await runner.RunAsync("pdftoppm",
            ["-png", "-f", page.ToString(), "-l", page.ToString(), "-scale-to", scaleTo.ToString(), "-singlefile", pdf, outputPrefix],
            TimeSpan.FromSeconds(90), ct);
        var file = outputPrefix + ".png";
        return result.Success && File.Exists(file) ? file : null;
    }
}
