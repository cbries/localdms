using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.Infrastructure.Extraction;

/// <summary>TXT, Markdown, CSV und HTML (HTML wird nur in Text umgewandelt, nie gerendert).</summary>
public sealed class PlainTextExtractor : IDocumentExtractor
{
    private const long MaxBytes = 20 * 1024 * 1024;

    public bool CanHandle(FileFormat format) => format is FileFormat.PlainText or FileFormat.Markdown or FileFormat.Csv or FileFormat.Html;

    public async Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct)
    {
        var info = new FileInfo(path);
        var result = new ExtractionResult { Engine = "Text", EngineVersion = "1", HasRealPages = false };
        var length = (int)Math.Min(info.Length, MaxBytes);
        var buffer = new byte[length];
        await using (var stream = info.OpenRead())
        {
            await stream.ReadExactlyAsync(buffer, ct);
        }
        if (info.Length > MaxBytes) result.Notes.Add($"Nur die ersten {MaxBytes / 1024 / 1024} MB wurden indexiert.");
        if (FileFormats.LooksBinary(buffer))
            throw new DocumentProcessingException("Die Datei enthält Binärdaten und ist keine Textdatei.", DocumentProcessingException.SignatureMismatch);

        var encoding = FileFormats.DetectTextEncoding(buffer);
        var text = encoding.GetString(buffer);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        result.Metadata["text_encoding"] = encoding.WebName;

        if (format == FileFormat.Html)
        {
            result.Title = HtmlText.Title(text);
            text = HtmlText.ToText(text);
        }

        var sections = TextPaginator.Split(TextNormalizer.CleanExtractedText(text));
        for (var i = 0; i < sections.Count; i++) result.Pages.Add(new ExtractedPage(i + 1, sections[i], PageTextSource.Plain));
        return result;
    }
}
