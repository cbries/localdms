using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Dms.Infrastructure.Ai;

/// <summary>Versionierte Prompt-Vorlage; die Version enthält einen Hash des Inhalts und wird mit jedem KI-Ergebnis gespeichert.</summary>
public sealed record PromptTemplate(string Name, string Text, string Version)
{
    public string Render(IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(Text);
        foreach (var (key, value) in values) sb.Replace("{{" + key + "}}", value);
        return sb.ToString();
    }
}

/// <summary>Lädt die als Ressource eingebetteten Prompts (Ordner <c>Prompts/</c>).</summary>
public static class PromptLibrary
{
    private static readonly ConcurrentDictionary<string, PromptTemplate> Cache = new();

    public static PromptTemplate Classification => Get("classification");
    public static PromptTemplate Assistant => Get("assistant");
    public static PromptTemplate VisionTranscription => Get("vision-transcription");

    public static PromptTemplate Get(string name) => Cache.GetOrAdd(name, static n =>
    {
        var assembly = typeof(PromptLibrary).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith($".Prompts.{n}.md", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Prompt \"{n}\" ist nicht eingebettet.");
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd().Replace("\r\n", "\n").Trim();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];
        return new PromptTemplate(n, text, $"{n}-v1-{hash}");
    });
}
