using Dms.Core.Domain;

namespace Dms.Infrastructure.Extraction;

public sealed record ExtractedPage(int PageNumber, string Text, PageTextSource Source, double? OcrConfidence = null);

public sealed class ExtractionResult
{
    public List<ExtractedPage> Pages { get; } = [];
    /// <summary>Echte Seiten (PDF, Folien, Tabellenblätter) oder virtuelle Abschnitte bei Fließtext.</summary>
    public bool HasRealPages { get; set; } = true;
    public Dictionary<string, object?> Metadata { get; } = new(StringComparer.Ordinal);
    public string? Title { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string Engine { get; set; } = string.Empty;
    public string? EngineVersion { get; set; }
    /// <summary>Für Bilder und gescannte Dokumente: Text kann nur per OCR gewonnen werden.</summary>
    public bool RequiresOcr { get; set; }
    /// <summary>Hinweise für das Protokoll (z. B. leere Seiten, abgeschnittene Tabellen).</summary>
    public List<string> Notes { get; } = [];
}

/// <summary>Fehler, die sich durch Wiederholen nicht beheben lassen (verschlüsselt, beschädigt, nicht unterstützt).</summary>
public sealed class DocumentProcessingException(string message, string reason, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;

    public const string Encrypted = "encrypted";
    public const string Corrupt = "corrupt";
    public const string Unsupported = "unsupported";
    public const string Missing = "missing";
    public const string TooLarge = "too-large";
    public const string SignatureMismatch = "signature-mismatch";
}

/// <summary>Erweiterungspunkt für weitere Dokumentformate.</summary>
public interface IDocumentExtractor
{
    bool CanHandle(FileFormat format);
    Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct);
}
