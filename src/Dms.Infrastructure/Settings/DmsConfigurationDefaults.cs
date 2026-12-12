using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

namespace Dms.Infrastructure.Settings;

/// <summary>
/// Gemeinsame Konfigurations-Standardwerte für Web und Worker. Sie werden als erste (niedrigste) Konfigurationsquelle
/// eingefügt und können über appsettings.json, Umgebungsvariablen oder die Einstellungsseite überschrieben werden.
/// </summary>
public static class DmsConfigurationDefaults
{
    /// <summary>Bevorzugte Sprachmodelle (absteigend). gemma4:e4b ist multimodal und kann zusätzlich Seitenbilder lesen.</summary>
    public static readonly string[] PreferredModels = ["gemma4:e4b", "qwen3:8b", "llama3.1:8b", "mistral", "llama3.2:3b"];

    /// <summary>Bevorzugte Embedding-Modelle; bge-m3 ist mehrsprachig und für deutsche Texte gut geeignet.</summary>
    public static readonly string[] PreferredEmbeddingModels = ["bge-m3", "nomic-embed-text", "mxbai-embed-large"];

    public static IReadOnlyDictionary<string, string?> Values()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < PreferredModels.Length; i++) values[$"Ollama:PreferredModels:{i}"] = PreferredModels[i];
        for (var i = 0; i < PreferredEmbeddingModels.Length; i++) values[$"Ollama:PreferredEmbeddingModels:{i}"] = PreferredEmbeddingModels[i];
        return values;
    }

    public static IConfigurationManager AddDmsDefaults(this IConfigurationManager configuration)
    {
        configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = Values() });
        return configuration;
    }
}
