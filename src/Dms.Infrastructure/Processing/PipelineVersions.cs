using Dms.Core.Domain;

namespace Dms.Infrastructure.Processing;

/// <summary>
/// Versionen der Verarbeitungsschritte. Wird eine Version erhöht, kann die Wartung betroffene Dokumente gezielt neu verarbeiten,
/// ohne bereits aktuelle Schritte zu wiederholen.
/// </summary>
public static class PipelineVersions
{
    public const int Import = 1;
    /// <summary>3: Schwache OCR-Ergebnisse werden bei aktivierter Schräglagenkorrektur erneut erkannt.</summary>
    public const int Extract = 3;
    public const int Ocr = 2;
    public const int Index = 1;
    public const int Thumbnail = 1;
    public const int Classify = 1;
    public const int Embed = 1;

    public static int For(PipelineStep step) => step switch
    {
        PipelineStep.Import => Import,
        PipelineStep.Extract => Extract,
        PipelineStep.Ocr => Ocr,
        PipelineStep.Index => Index,
        PipelineStep.Thumbnail => Thumbnail,
        PipelineStep.Classify => Classify,
        PipelineStep.Embed => Embed,
        _ => 1,
    };
}
