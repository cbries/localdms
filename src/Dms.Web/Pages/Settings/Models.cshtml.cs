using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Settings;
using Dms.Web.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages.Settings;

public sealed class ModelsModel(
    OllamaClient ollama,
    ModelResolver resolver,
    SettingsService settingsService,
    ModelPullManager pulls,
    EmbeddingService embeddings,
    Notifier notifier,
    AuditService audit,
    ILogger<ModelsModel> logger) : PageModel
{
    public sealed class SelectionInput
    {
        public string? Classification { get; set; }
        public string? Extraction { get; set; }
        public string? Chat { get; set; }
        public string? Vision { get; set; }
        public string? Embedding { get; set; }
    }

    public sealed record Suggestion(string Name, string Description, bool Embedding);

    /// <summary>Kurzbeschreibungen bekannter Modelle für die Download-Vorschläge (reine UI-Hinweise).</summary>
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bge-m3"] = "Mehrsprachig, sehr gut für deutsche Texte · ca. 1,2 GB",
        ["nomic-embed-text"] = "Klein und schnell, vorwiegend Englisch · ca. 0,3 GB",
        ["mxbai-embed-large"] = "Englisch, hohe Qualität · ca. 0,7 GB",
        ["gemma4:e4b"] = "Multimodal (Text + Seitenbilder), gutes Deutsch",
        ["qwen3:8b"] = "Starkes Textmodell für Extraktion · ca. 5 GB",
        ["llama3.1:8b"] = "Solides Allround-Modell · ca. 5 GB",
        ["mistral"] = "Kompakt und schnell · ca. 4 GB",
        ["llama3.2:3b"] = "Sehr klein – für schwache Hardware · ca. 2 GB",
    };

    public OllamaStatus Status { get; private set; } = null!;
    public IReadOnlyList<OllamaModelDetails> Installed { get; private set; } = [];
    public IReadOnlyList<OllamaRunningModel> Running { get; private set; } = [];
    public ResolvedModels Resolved { get; private set; } = ResolvedModels.None;
    public ModelRecommendation? Recommendation { get; private set; }
    public SelectionInput Configured { get; private set; } = new();
    public IReadOnlyList<PullState> Pulls { get; private set; } = [];
    public IReadOnlyList<Suggestion> Suggestions { get; private set; } = [];
    public EmbeddingCoverage? Coverage { get; private set; }
    public bool AiEnabled { get; private set; }
    public string? LoadError { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnPostSelectAsync(SelectionInput input, CancellationToken ct)
    {
        static string Clean(string? value) => (value ?? string.Empty).Trim();
        var before = await settingsService.GetAsync(ct);
        // Verglichen wird das tatsächlich genutzte Modell: "Automatisch" → "bge-m3" ist kein Wechsel, wenn bisher schon bge-m3 lief.
        var previousEmbedding = (await resolver.ResolveAsync(ct)).Embedding ?? Clean(before.Ollama.EmbeddingModel);
        await settingsService.UpdateAsync(s =>
        {
            s.Ollama.ClassificationModel = Clean(input.Classification);
            s.Ollama.ExtractionModel = Clean(input.Extraction);
            s.Ollama.ChatModel = Clean(input.Chat);
            s.Ollama.VisionModel = Clean(input.Vision);
            s.Ollama.EmbeddingModel = Clean(input.Embedding);
        }, ct);
        resolver.Invalidate();
        embeddings.Invalidate();
        await notifier.SettingsChangedAsync(ct);
        await audit.RecordAsync(AuditActions.ModelChanged, "settings", "ollama.models", input, ct: ct);

        var message = "Modellauswahl gespeichert.";
        var currentEmbedding = (await resolver.ResolveAsync(ct)).Embedding ?? Clean(input.Embedding);
        if (previousEmbedding.Length > 0 && currentEmbedding.Length > 0 && !ModelRecommender.SameModel(previousEmbedding, currentEmbedding))
        {
            message += $" Das Embedding-Modell wechselt von {previousEmbedding} zu {currentEmbedding}: Die semantische Suche ist eingeschränkt, bis die Dokumente neu eingebettet sind";
            message += before.Ai.Enabled && before.Ai.AutoEmbed && before.Search.SemanticEnabled
                ? " – das geschieht automatisch im Hintergrund."
                : ". Dafür müssen unter Einstellungen → Allgemein die KI-Funktionen, die semantische Suche und „Embeddings automatisch erzeugen“ eingeschaltet sein.";
        }
        TempData["Success"] = message;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPullAsync(string? model, bool confirm, CancellationToken ct)
    {
        model = (model ?? string.Empty).Trim();
        if (!confirm)
        {
            TempData["Error"] = "Bitte den Download ausdrücklich bestätigen.";
            return RedirectToPage();
        }
        if (model.Length is 0 or > 200 || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            TempData["Error"] = "Ungültiger Modellname.";
            return RedirectToPage();
        }
        if (!await ollama.IsAvailableAsync(ct))
        {
            TempData["Error"] = "Ollama ist nicht erreichbar – der Download kann nicht gestartet werden.";
            return RedirectToPage();
        }
        pulls.Start(model);
        await audit.RecordAsync(AuditActions.ModelPulled, "model", model, new { started = true }, ct: ct);
        TempData["Success"] = $"Download von „{model}“ gestartet. Er läuft im Hintergrund weiter, auch wenn Sie die Seite verlassen.";
        return RedirectToPage();
    }

    public bool IsLoaded(string name) => Running.Any(r => ModelRecommender.SameModel(r.Name, name));

    public IEnumerable<string> UsedFor(string name)
    {
        if (Resolved.Classification is { } c && ModelRecommender.SameModel(c, name)) yield return "Analyse";
        if (Resolved.Extraction is { } e && ModelRecommender.SameModel(e, name) && Resolved.Extraction != Resolved.Classification) yield return "Extraktion";
        if (Resolved.Chat is { } ch && ModelRecommender.SameModel(ch, name) && Resolved.Chat != Resolved.Classification) yield return "Assistent";
        if (Resolved.Vision is { } v && ModelRecommender.SameModel(v, name)) yield return "Bilder";
        if (Resolved.Embedding is { } em && ModelRecommender.SameModel(em, name)) yield return "Embeddings";
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        AiEnabled = settings.Ai.Enabled;
        Configured = new SelectionInput
        {
            Classification = settings.Ollama.ClassificationModel,
            Extraction = settings.Ollama.ExtractionModel,
            Chat = settings.Ollama.ChatModel,
            Vision = settings.Ollama.VisionModel,
            Embedding = settings.Ollama.EmbeddingModel,
        };
        Pulls = pulls.States;
        Status = await ollama.GetStatusAsync(true, ct);
        try
        {
            Coverage = await embeddings.GetCoverageAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Embedding-Abdeckung konnte nicht ermittelt werden.");
        }
        if (!Status.Available) return;

        try
        {
            Installed = (await ollama.ListModelDetailsAsync(ct)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
            Running = await ollama.ListRunningAsync(ct);
            Resolved = await resolver.ResolveAsync(ct, refresh: true);
            Recommendation = ModelRecommender.Recommend(Installed, settings.Ollama.PreferredModels, settings.Ollama.PreferredEmbeddingModels);
        }
        catch (OllamaException ex)
        {
            LoadError = ex.Message;
        }

        bool IsInstalled(string name) => Installed.Any(m => ModelRecommender.SameModel(m.Name, name));
        var suggestions = new List<Suggestion>();
        if (!Installed.Any(m => m.SupportsEmbedding))
            suggestions.AddRange(settings.Ollama.PreferredEmbeddingModels.Where(n => !IsInstalled(n)).Take(3)
                .Select(n => new Suggestion(n, Descriptions.GetValueOrDefault(n, "Embedding-Modell"), true)));
        if (!Installed.Any(m => m.SupportsCompletion && !m.SupportsEmbedding))
            suggestions.AddRange(settings.Ollama.PreferredModels.Where(n => !IsInstalled(n)).Take(3)
                .Select(n => new Suggestion(n, Descriptions.GetValueOrDefault(n, "Sprachmodell"), false)));
        Suggestions = suggestions;
    }
}
