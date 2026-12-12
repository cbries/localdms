using System.Text.Json.Serialization;
using Dms.Infrastructure.Ai;

namespace Dms.Infrastructure.Settings;

/// <summary>
/// Zur Laufzeit änderbare Einstellungen. Standardwerte stammen aus appsettings/Umgebungsvariablen;
/// Änderungen aus der Weboberfläche werden als Abweichungen in <c>application_settings</c> gespeichert.
/// </summary>
public sealed class DmsSettings
{
    public OllamaSettings Ollama { get; set; } = new();
    public AiSettings Ai { get; set; } = new();
    public OcrSettings Ocr { get; set; } = new();
    public ProcessingSettings Processing { get; set; } = new();
    public SearchSettings Search { get; set; } = new();
    public RetentionSettings Retention { get; set; } = new();
}

public sealed class OllamaSettings
{
    public string BaseUrl { get; set; } = "http://host.docker.internal:11434";
    public string ClassificationModel { get; set; } = string.Empty;
    /// <summary>Modell für die Extraktion strukturierter Felder; leer = Klassifizierungsmodell.</summary>
    public string ExtractionModel { get; set; } = string.Empty;
    /// <summary>Modell für den Dokumentenassistenten; leer = Klassifizierungsmodell.</summary>
    public string ChatModel { get; set; } = string.Empty;
    /// <summary>Embedding-Modell für die semantische Suche (Standard kommt aus der Konfiguration, z. B. "bge-m3").</summary>
    public string EmbeddingModel { get; set; } = string.Empty;
    /// <summary>Multimodales Modell für schwer lesbare Seiten; leer = Klassifizierungsmodell, sofern es Bilder unterstützt.</summary>
    public string VisionModel { get; set; } = string.Empty;
    public int MaxConcurrentRequests { get; set; } = 1;
    public int RequestTimeoutSeconds { get; set; } = 300;
    /// <summary>Kontextfenster (num_ctx) für Klassifizierung und Assistent; wird bei Abschneiden einmalig vergrößert.</summary>
    public int ContextWindow { get; set; } = 8192;
    public int MaxContextWindow { get; set; } = 32768;
    /// <summary>Wie lange Ollama ein Modell nach der letzten Anfrage im Speicher hält (z. B. "5m", "0" = sofort entladen).</summary>
    public string KeepAlive { get; set; } = "5m";
    /// <summary>Modellbezogene Ressourcenlimits (num_ctx, num_thread, num_gpu) je Modellname.</summary>
    public List<ModelProfile> ModelProfiles { get; set; } = [];
    /// <summary>
    /// Bevorzugte Sprachmodelle in absteigender Reihenfolge. Ist kein Modell explizit gewählt, wird das erste installierte
    /// Modell dieser Liste verwendet (danach eine Heuristik über alle installierten Modelle).
    /// </summary>
    public List<string> PreferredModels { get; set; } = [];
    /// <summary>Bevorzugte Embedding-Modelle (Vorschläge in der Modellverwaltung).</summary>
    public List<string> PreferredEmbeddingModels { get; set; } = [];

    // Abgeleitete Werte – nicht serialisieren, sonst landen sie als vermeintliche Abweichung in application_settings.
    [JsonIgnore] public string EffectiveClassificationModel => ClassificationModel.Trim();
    [JsonIgnore] public string EffectiveExtractionModel => Fallback(ExtractionModel, ClassificationModel);
    [JsonIgnore] public string EffectiveChatModel => Fallback(ChatModel, ClassificationModel);
    [JsonIgnore] public string EffectiveVisionModel => Fallback(VisionModel, ClassificationModel);

    /// <summary>Profil zu einem Modell; "bge-m3" und "bge-m3:latest" gelten als dasselbe Modell, ein exakter Eintrag hat Vorrang.</summary>
    public ModelProfile? ProfileFor(string model) =>
        ModelProfiles.FirstOrDefault(p => string.Equals(p.Model.Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? ModelProfiles.FirstOrDefault(p => ModelRecommender.SameModel(p.Model, model));

    private static string Fallback(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback.Trim() : value.Trim();
}

public sealed class ModelProfile
{
    public string Model { get; set; } = string.Empty;
    public int? ContextWindow { get; set; }
    public int? Threads { get; set; }
    /// <summary>Anzahl der auf die GPU ausgelagerten Schichten (0 = nur CPU).</summary>
    public int? GpuLayers { get; set; }
    public string? KeepAlive { get; set; }
}

public sealed class AiSettings
{
    /// <summary>Hauptschalter für sämtliche KI-Funktionen.</summary>
    public bool Enabled { get; set; } = true;
    public bool AutoClassify { get; set; } = true;
    public bool AutoEmbed { get; set; } = true;
    /// <summary>Maximale Anzahl Zeichen Dokumenttext, die an das Modell übergeben werden.</summary>
    public int MaxInputChars { get; set; } = 30000;
    /// <summary>Seitenbilder an multimodale Modelle senden, wenn die OCR-Qualität schwach ist.</summary>
    public bool UseImagesForPoorText { get; set; } = true;
    /// <summary>Schwach erkannte Seiten zusätzlich durch das multimodale Modell transkribieren lassen (rechenintensiv).</summary>
    public bool VisionTranscription { get; set; }
    public int MaxVisionPages { get; set; } = 3;
    /// <summary>Unterhalb dieser Konfidenz wird ein Dokument zur Prüfung markiert.</summary>
    public double ReviewThreshold { get; set; } = 0.6;
    public int AssistantMaxSources { get; set; } = 8;
}

public enum OcrMode { Auto = 0, Always = 1, Never = 2 }

public sealed class OcrSettings
{
    public bool Enabled { get; set; } = true;
    public OcrMode Mode { get; set; } = OcrMode.Auto;
    /// <summary>Tesseract-Sprachen, z. B. "deu+eng".</summary>
    public string Languages { get; set; } = "deu+eng";
    public bool Deskew { get; set; } = true;
    public bool RotatePages { get; set; } = true;
    /// <summary>Threads je OCR-Vorgang (ocrmypdf --jobs). 0 = automatisch.</summary>
    public int ThreadsPerJob { get; set; }
    public int TimeoutSeconds { get; set; } = 900;
    /// <summary>Tesseract-Zeitlimit je Seite in Sekunden.</summary>
    public int PageTimeoutSeconds { get; set; } = 180;
    /// <summary>Seiten über dieser Größe (Megapixel) werden nicht per OCR verarbeitet.</summary>
    public int SkipBigMegapixels { get; set; } = 150;
}

public sealed class ProcessingSettings
{
    public bool Paused { get; set; }
    public int IoConcurrency { get; set; } = 2;
    public int OcrConcurrency { get; set; } = 2;
    public int AiConcurrency { get; set; } = 1;
    public int MaxFileSizeMb { get; set; } = 250;
    /// <summary>Wartezeit, bis eine neue Datei als vollständig geschrieben gilt.</summary>
    public int FileStabilitySeconds { get; set; } = 5;
    public int DefaultScanIntervalMinutes { get; set; } = 60;
    public bool GenerateThumbnails { get; set; } = true;
    /// <summary>Office-Dokumente für die Vorschau nach PDF konvertieren (benötigt LibreOffice im Worker-Image).</summary>
    public bool ConvertOfficeToPdf { get; set; } = true;
}

public sealed class SearchSettings
{
    public bool SemanticEnabled { get; set; } = true;
    public bool FuzzyEnabled { get; set; } = true;
    /// <summary>Mindestähnlichkeit (pg_trgm) für Tippfehler-Erweiterungen.</summary>
    public double FuzzyThreshold { get; set; } = 0.45;
    public int PageSize { get; set; } = 25;
    /// <summary>Zielgröße eines Textabschnitts (Zeichen) für semantische Suche und Assistent.</summary>
    public int ChunkSize { get; set; } = 1200;
    /// <summary>Überlappung benachbarter Abschnitte in Zeichen.</summary>
    public int ChunkOverlap { get; set; } = 200;
    /// <summary>
    /// Mindest-Kosinusähnlichkeit, ab der ein rein semantischer Treffer angezeigt wird. Modellabhängig: bei bge-m3 liegen
    /// passende Umschreibungen gemessen bei 0,44–0,67, fachfremde Dokumente bei 0,30–0,42.
    /// </summary>
    public double SemanticMinSimilarity { get; set; } = 0.4;
    /// <summary>Maximale Wartezeit auf das Anfrage-Embedding; danach wird nur klassisch gesucht.</summary>
    public int SemanticTimeoutSeconds { get; set; } = 6;
}

/// <summary>
/// Wertebereiche, die sowohl die Einstellungsseite als auch die Verarbeitung erzwingen. Eine Quelle, damit die Oberfläche
/// keine Werte anbietet, die der Code später stillschweigend abschneidet (z. B. bei Überschreibung per Umgebungsvariable).
/// </summary>
public static class SettingLimits
{
    public const int MaxVisionPagesMin = 1;
    public const int MaxVisionPagesMax = 8;
    public const int AssistantSourcesMin = 2;
    public const int AssistantSourcesMax = 20;
    public const int ChunkSizeMin = 300;
    public const int ChunkSizeMax = 4000;
    /// <summary>Zusätzlich gilt: höchstens die halbe Abschnittsgröße.</summary>
    public const int ChunkOverlapMax = ChunkSizeMax / 2;
    public const int SemanticTimeoutMin = 1;
    public const int SemanticTimeoutMax = 60;
    public const int LaneConcurrencyMax = 16;
    /// <summary>Mehr parallele KI-Jobs bringen bei lokalen Modellen nichts; sie würden nur Arbeitsspeicher binden.</summary>
    public const int AiConcurrencyMax = 8;
}

public sealed class RetentionSettings
{
    public int ProcessingEventsDays { get; set; } = 30;
    public int FinishedJobsDays { get; set; } = 14;
    public int AuditEventsDays { get; set; } = 730;
}
