using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dms.Infrastructure.Jobs;

/// <summary>Nutzdaten der Jobs (als jsonb gespeichert).</summary>
public sealed class JobPayload
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Relativer Pfad innerhalb der Quelle (Import).</summary>
    public string? Path { get; set; }
    /// <summary>Bereits erledigte Schritte trotzdem erneut ausführen.</summary>
    public bool? Force { get; set; }
    /// <summary>Nur bestimmte Schritte erzwingen (z. B. "ocr").</summary>
    public string? Reason { get; set; }
    /// <summary>Seitenzahlen für gezielte Nachverarbeitung.</summary>
    public List<int>? Pages { get; set; }
    /// <summary>Für gezielte Qualitätsprüfung Tesseract direkt statt OCRmyPDF verwenden.</summary>
    public bool? ForceTesseract { get; set; }
    /// <summary>Vollständiger Scan (inkl. Erkennung fehlender Dateien) statt nur geänderter Pfade.</summary>
    public bool? FullScan { get; set; }
    /// <summary>Optionale Liste geänderter Pfade aus dem Dateiwächter.</summary>
    public List<string>? Paths { get; set; }

    public static JobPayload Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JobPayload();
        try
        {
            return JsonSerializer.Deserialize<JobPayload>(json, JsonOptions) ?? new JobPayload();
        }
        catch (JsonException)
        {
            return new JobPayload();
        }
    }
}
