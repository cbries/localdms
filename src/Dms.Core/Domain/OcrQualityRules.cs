namespace Dms.Core.Domain;

public static class OcrQualityRules
{
    public const double LowConfidenceThreshold = 50;

    public static bool IsLowConfidence(PageTextSource source, double? confidence) =>
        source == PageTextSource.Ocr && confidence is { } value && value < LowConfidenceThreshold;
}
