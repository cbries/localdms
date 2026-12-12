using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Ai;

public sealed record ModelRecommendation(string? Text, string? Vision, string? Embedding, IReadOnlyList<string> Notes);

/// <summary>
/// Schlägt aus den installierten Modellen passende Modelle vor. Es sind keine Modellnamen im Code hinterlegt:
/// Vorrang haben die konfigurierten Vorzugslisten (appsettings / Einstellungen), danach entscheidet eine Heuristik
/// über Fähigkeiten (vision, embedding) und Modellgröße.
/// </summary>
public static class ModelRecommender
{
    /// <summary>Bevorzugter Größenbereich (Milliarden Parameter) für Klassifizierung auf Heim-Hardware.</summary>
    private const double IdealBillions = 8;

    public static ModelRecommendation Recommend(IReadOnlyList<OllamaModelDetails> installed, IReadOnlyList<string> preferred, IReadOnlyList<string> preferredEmbedding)
    {
        var notes = new List<string>();
        var text = installed.Where(m => m.SupportsCompletion && !m.SupportsEmbedding)
            .OrderByDescending(m => TextScore(m, preferred)).FirstOrDefault();
        var vision = installed.Where(m => m.SupportsVision)
            .OrderByDescending(m => PreferenceScore(m.Name, preferred))
            .ThenBy(m => m.ParameterBillions ?? 99).FirstOrDefault();
        var embedding = installed.Where(m => m.SupportsEmbedding)
            .OrderByDescending(m => PreferenceScore(m.Name, preferredEmbedding))
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (text is null) notes.Add("Kein Sprachmodell installiert – KI-Klassifizierung und Assistent sind nicht verfügbar.");
        if (embedding is null)
        {
            var suggestion = preferredEmbedding.FirstOrDefault();
            notes.Add(suggestion is null
                ? "Kein Embedding-Modell installiert – die Suche arbeitet ohne semantische Komponente."
                : $"Kein Embedding-Modell installiert. Empfehlung: \"{suggestion}\" in der Modellverwaltung herunterladen.");
        }
        return new ModelRecommendation(text?.Name, vision?.Name, embedding?.Name, notes);
    }

    private static double TextScore(OllamaModelDetails model, IReadOnlyList<string> preferred)
    {
        var score = PreferenceScore(model.Name, preferred);
        var billions = model.ParameterBillions;
        if (billions is not null)
        {
            score += 200 - Math.Abs(billions.Value - IdealBillions) * 12;
            if (billions > 20) score -= 250; // auf typischer Heim-Hardware zu langsam für Massenverarbeitung
            if (billions < 2) score -= 150;  // zu ungenau für strukturierte Extraktion
        }
        if (model.Name.Contains("coder", StringComparison.OrdinalIgnoreCase) || model.Name.Contains("code", StringComparison.OrdinalIgnoreCase))
            score -= 180; // Code-Modelle sind für deutsche Fließtexte schlechter geeignet
        if (model.SupportsVision) score += 15;
        return score;
    }

    private static double PreferenceScore(string name, IReadOnlyList<string> preferred)
    {
        for (var i = 0; i < preferred.Count; i++)
        {
            var wanted = preferred[i].Trim();
            if (wanted.Length == 0) continue;
            if (SameModel(name, wanted)) return 1000 - i * 10;
        }
        return 0;
    }

    /// <summary>Vergleicht Modellnamen tolerant ("bge-m3" entspricht "bge-m3:latest").</summary>
    public static bool SameModel(string a, string b)
    {
        static string Normalize(string n)
        {
            n = n.Trim().ToLowerInvariant();
            return n.EndsWith(":latest", StringComparison.Ordinal) ? n[..^7] : n;
        }
        return Normalize(a) == Normalize(b);
    }
}

public sealed record ResolvedModels(
    string? Classification,
    string? Extraction,
    string? Chat,
    string? Vision,
    string? Embedding,
    bool ClassificationAutomatic,
    bool EmbeddingAutomatic,
    string? Problem,
    string? EmbeddingProblem,
    IReadOnlyList<OllamaModelDetails> Installed)
{
    public static readonly ResolvedModels None = new(null, null, null, null, null, false, false, "Ollama ist nicht erreichbar.", "Ollama ist nicht erreichbar.", []);
    public OllamaModelDetails? Details(string? name) => name is null ? null : Installed.FirstOrDefault(m => ModelRecommender.SameModel(m.Name, name));
}

/// <summary>
/// Ermittelt die tatsächlich verwendeten Modelle: explizit konfigurierte Modelle haben Vorrang; leere Einstellungen werden
/// automatisch über <see cref="ModelRecommender"/> aufgelöst. Ergebnis wird kurz zwischengespeichert.
/// </summary>
public sealed class ModelResolver(OllamaClient ollama, SettingsService settingsService, TimeProvider time, ILogger<ModelResolver> logger)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);
    private (ResolvedModels Models, DateTimeOffset At, string Fingerprint)? _cache;

    public async Task<ResolvedModels> ResolveAsync(CancellationToken ct = default, bool refresh = false)
    {
        var settings = await settingsService.GetAsync(ct);
        var o = settings.Ollama;
        var fingerprint = string.Join('|', o.BaseUrl, o.ClassificationModel, o.ExtractionModel, o.ChatModel, o.VisionModel, o.EmbeddingModel,
            string.Join(',', o.PreferredModels), string.Join(',', o.PreferredEmbeddingModels));
        if (!refresh && _cache is { } c && c.Fingerprint == fingerprint && time.GetUtcNow() - c.At < CacheDuration) return c.Models;

        if (!await ollama.IsAvailableAsync(ct)) return ResolvedModels.None;
        IReadOnlyList<OllamaModelDetails> installed;
        try
        {
            installed = await ollama.ListModelDetailsAsync(ct);
        }
        catch (OllamaException ex)
        {
            return ResolvedModels.None with { Problem = ex.Message, EmbeddingProblem = ex.Message };
        }

        var recommendation = ModelRecommender.Recommend(installed, o.PreferredModels, o.PreferredEmbeddingModels);
        string? Installed(string name) => installed.FirstOrDefault(m => ModelRecommender.SameModel(m.Name, name))?.Name;

        string? problem = null;
        var classificationAutomatic = string.IsNullOrWhiteSpace(o.ClassificationModel);
        var classification = classificationAutomatic ? recommendation.Text : Installed(o.ClassificationModel.Trim());
        if (classification is null)
            problem = classificationAutomatic
                ? "Es ist kein geeignetes Sprachmodell in Ollama installiert."
                : $"Das gewählte Modell \"{o.ClassificationModel.Trim()}\" ist in Ollama nicht installiert.";

        string? Pick(string configured) => string.IsNullOrWhiteSpace(configured) ? classification : Installed(configured.Trim()) ?? classification;
        var extraction = Pick(o.ExtractionModel);
        var chat = Pick(o.ChatModel);

        string? vision;
        if (!string.IsNullOrWhiteSpace(o.VisionModel)) vision = Installed(o.VisionModel.Trim());
        else if (classification is not null && installed.FirstOrDefault(m => m.Name == classification)?.SupportsVision == true) vision = classification;
        else vision = recommendation.Vision;

        string? embeddingProblem = null;
        var embeddingAutomatic = string.IsNullOrWhiteSpace(o.EmbeddingModel);
        var embedding = embeddingAutomatic ? recommendation.Embedding : Installed(o.EmbeddingModel.Trim());
        if (embedding is null)
            embeddingProblem = embeddingAutomatic
                ? "Es ist kein Embedding-Modell installiert."
                : $"Das Embedding-Modell \"{o.EmbeddingModel.Trim()}\" ist nicht installiert. Es kann in der Modellverwaltung heruntergeladen werden.";
        else if (installed.FirstOrDefault(m => m.Name == embedding) is { SupportsEmbedding: false, Capabilities.Count: > 0 })
        {
            embeddingProblem = $"Das Modell \"{embedding}\" unterstützt keine Embeddings.";
            embedding = null;
        }

        var resolved = new ResolvedModels(classification, extraction, chat, vision, embedding, classificationAutomatic, embeddingAutomatic, problem, embeddingProblem, installed);
        if (_cache is null || _cache.Value.Models.Classification != resolved.Classification || _cache.Value.Models.Embedding != resolved.Embedding)
            logger.LogInformation("KI-Modelle: Text={Text}{Auto}, Vision={Vision}, Embedding={Embedding}", resolved.Classification ?? "–",
                classificationAutomatic ? " (automatisch)" : string.Empty, resolved.Vision ?? "–", resolved.Embedding ?? "–");
        _cache = (resolved, time.GetUtcNow(), fingerprint);
        return resolved;
    }

    public void Invalidate() => _cache = null;
}
