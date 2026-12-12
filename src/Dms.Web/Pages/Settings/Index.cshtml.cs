using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Settings;

public sealed partial class IndexModel(
    SettingsService settingsService,
    OllamaClient ollama,
    ModelResolver resolver,
    IDbContextFactory<DmsDbContext> dbFactory,
    Notifier notifier,
    AuditService audit) : PageModel
{
    public sealed class InputModel
    {
        // KI
        public bool AiEnabled { get; set; }
        public bool AutoClassify { get; set; }
        public bool AutoEmbed { get; set; }
        public bool UseImagesForPoorText { get; set; }
        public bool VisionTranscription { get; set; }
        [Range(SettingLimits.MaxVisionPagesMin, SettingLimits.MaxVisionPagesMax, ErrorMessage = "{1}–{2} Seiten")] public int MaxVisionPages { get; set; }
        [Range(2000, 400000, ErrorMessage = "2.000–400.000 Zeichen")] public int MaxInputChars { get; set; }
        [Range(0, 100, ErrorMessage = "0–100 %")] public int ReviewThresholdPercent { get; set; }
        [Range(SettingLimits.AssistantSourcesMin, SettingLimits.AssistantSourcesMax, ErrorMessage = "{1}–{2} Abschnitte")] public int AssistantMaxSources { get; set; }

        // Ollama
        [Required(ErrorMessage = "Bitte die Adresse des Ollama-Servers angeben."), StringLength(300)]
        public string OllamaUrl { get; set; } = string.Empty;
        [Range(1, 8, ErrorMessage = "1–8")] public int MaxConcurrentRequests { get; set; }
        [Range(30, 7200, ErrorMessage = "30–7200 Sekunden")] public int RequestTimeoutSeconds { get; set; }
        [Range(2048, 262144, ErrorMessage = "2.048–262.144 Token")] public int ContextWindow { get; set; }
        [Range(2048, 262144, ErrorMessage = "2.048–262.144 Token")] public int MaxContextWindow { get; set; }
        [Required(ErrorMessage = "Bitte eine Haltedauer angeben (z. B. 5m)."), StringLength(20)]
        public string KeepAlive { get; set; } = "5m";

        // OCR
        public bool OcrEnabled { get; set; }
        public OcrMode OcrMode { get; set; }
        [Required(ErrorMessage = "Bitte mindestens eine Sprache angeben."), StringLength(200)]
        public string OcrLanguages { get; set; } = "deu+eng";
        public bool Deskew { get; set; }
        public bool RotatePages { get; set; }
        [Range(0, 64, ErrorMessage = "0–64")] public int ThreadsPerJob { get; set; }
        [Range(60, 14400, ErrorMessage = "60–14.400 Sekunden")] public int OcrTimeoutSeconds { get; set; }
        [Range(10, 3600, ErrorMessage = "10–3.600 Sekunden")] public int PageTimeoutSeconds { get; set; }
        [Range(10, 2000, ErrorMessage = "10–2.000 Megapixel")] public int SkipBigMegapixels { get; set; }

        // Verarbeitung
        [Range(1, SettingLimits.LaneConcurrencyMax, ErrorMessage = "{1}–{2}")] public int IoConcurrency { get; set; }
        [Range(1, SettingLimits.LaneConcurrencyMax, ErrorMessage = "{1}–{2}")] public int OcrConcurrency { get; set; }
        [Range(1, SettingLimits.AiConcurrencyMax, ErrorMessage = "{1}–{2}")] public int AiConcurrency { get; set; }
        [Range(1, 4096, ErrorMessage = "1–4.096 MB")] public int MaxFileSizeMb { get; set; }
        [Range(1, 600, ErrorMessage = "1–600 Sekunden")] public int FileStabilitySeconds { get; set; }
        [Range(0, 10080, ErrorMessage = "0–10.080 Minuten")] public int DefaultScanIntervalMinutes { get; set; }
        public bool GenerateThumbnails { get; set; }
        public bool ConvertOfficeToPdf { get; set; }

        // Suche
        public bool SemanticEnabled { get; set; }
        public bool FuzzyEnabled { get; set; }
        [Range(10, 90, ErrorMessage = "10–90 %")] public int FuzzyThresholdPercent { get; set; }
        [Range(10, 100, ErrorMessage = "10–100")] public int PageSize { get; set; }
        [Range(SettingLimits.ChunkSizeMin, SettingLimits.ChunkSizeMax, ErrorMessage = "{1}–{2} Zeichen")] public int ChunkSize { get; set; }
        [Range(0, SettingLimits.ChunkOverlapMax, ErrorMessage = "{1}–{2} Zeichen")] public int ChunkOverlap { get; set; }
        [Range(0, 100, ErrorMessage = "0–100 %")] public int SemanticMinSimilarityPercent { get; set; }
        [Range(SettingLimits.SemanticTimeoutMin, SettingLimits.SemanticTimeoutMax, ErrorMessage = "{1}–{2} Sekunden")] public int SemanticTimeoutSeconds { get; set; }

        // Aufbewahrung
        [Range(1, 3650, ErrorMessage = "1–3.650 Tage")] public int ProcessingEventsDays { get; set; }
        [Range(1, 3650, ErrorMessage = "1–3.650 Tage")] public int FinishedJobsDays { get; set; }
        [Range(30, 36500, ErrorMessage = "30–36.500 Tage")] public int AuditEventsDays { get; set; }

        public static InputModel From(DmsSettings s) => new()
        {
            AiEnabled = s.Ai.Enabled, AutoClassify = s.Ai.AutoClassify, AutoEmbed = s.Ai.AutoEmbed, UseImagesForPoorText = s.Ai.UseImagesForPoorText,
            VisionTranscription = s.Ai.VisionTranscription, MaxVisionPages = s.Ai.MaxVisionPages, MaxInputChars = s.Ai.MaxInputChars,
            ReviewThresholdPercent = (int)Math.Round(s.Ai.ReviewThreshold * 100), AssistantMaxSources = s.Ai.AssistantMaxSources,
            OllamaUrl = s.Ollama.BaseUrl, MaxConcurrentRequests = s.Ollama.MaxConcurrentRequests, RequestTimeoutSeconds = s.Ollama.RequestTimeoutSeconds,
            ContextWindow = s.Ollama.ContextWindow, MaxContextWindow = s.Ollama.MaxContextWindow, KeepAlive = s.Ollama.KeepAlive,
            OcrEnabled = s.Ocr.Enabled, OcrMode = s.Ocr.Mode, OcrLanguages = s.Ocr.Languages, Deskew = s.Ocr.Deskew, RotatePages = s.Ocr.RotatePages,
            ThreadsPerJob = s.Ocr.ThreadsPerJob, OcrTimeoutSeconds = s.Ocr.TimeoutSeconds, PageTimeoutSeconds = s.Ocr.PageTimeoutSeconds, SkipBigMegapixels = s.Ocr.SkipBigMegapixels,
            IoConcurrency = s.Processing.IoConcurrency, OcrConcurrency = s.Processing.OcrConcurrency, AiConcurrency = s.Processing.AiConcurrency,
            MaxFileSizeMb = s.Processing.MaxFileSizeMb, FileStabilitySeconds = s.Processing.FileStabilitySeconds,
            DefaultScanIntervalMinutes = s.Processing.DefaultScanIntervalMinutes, GenerateThumbnails = s.Processing.GenerateThumbnails, ConvertOfficeToPdf = s.Processing.ConvertOfficeToPdf,
            SemanticEnabled = s.Search.SemanticEnabled, FuzzyEnabled = s.Search.FuzzyEnabled, FuzzyThresholdPercent = (int)Math.Round(s.Search.FuzzyThreshold * 100),
            PageSize = s.Search.PageSize, ChunkSize = s.Search.ChunkSize, ChunkOverlap = s.Search.ChunkOverlap,
            SemanticMinSimilarityPercent = (int)Math.Round(s.Search.SemanticMinSimilarity * 100), SemanticTimeoutSeconds = s.Search.SemanticTimeoutSeconds,
            ProcessingEventsDays = s.Retention.ProcessingEventsDays, FinishedJobsDays = s.Retention.FinishedJobsDays, AuditEventsDays = s.Retention.AuditEventsDays,
        };

        public void ApplyTo(DmsSettings s)
        {
            s.Ai.Enabled = AiEnabled; s.Ai.AutoClassify = AutoClassify; s.Ai.AutoEmbed = AutoEmbed; s.Ai.UseImagesForPoorText = UseImagesForPoorText;
            s.Ai.VisionTranscription = VisionTranscription; s.Ai.MaxVisionPages = MaxVisionPages; s.Ai.MaxInputChars = MaxInputChars;
            s.Ai.ReviewThreshold = ReviewThresholdPercent / 100.0; s.Ai.AssistantMaxSources = AssistantMaxSources;
            s.Ollama.BaseUrl = OllamaClient.NormalizeBaseUrl(OllamaUrl).TrimEnd('/'); s.Ollama.MaxConcurrentRequests = MaxConcurrentRequests;
            s.Ollama.RequestTimeoutSeconds = RequestTimeoutSeconds; s.Ollama.ContextWindow = ContextWindow; s.Ollama.MaxContextWindow = MaxContextWindow;
            s.Ollama.KeepAlive = KeepAlive.Trim();
            s.Ocr.Enabled = OcrEnabled; s.Ocr.Mode = OcrMode; s.Ocr.Languages = OcrLanguages.Trim(); s.Ocr.Deskew = Deskew; s.Ocr.RotatePages = RotatePages;
            s.Ocr.ThreadsPerJob = ThreadsPerJob; s.Ocr.TimeoutSeconds = OcrTimeoutSeconds; s.Ocr.PageTimeoutSeconds = PageTimeoutSeconds; s.Ocr.SkipBigMegapixels = SkipBigMegapixels;
            s.Processing.IoConcurrency = IoConcurrency; s.Processing.OcrConcurrency = OcrConcurrency; s.Processing.AiConcurrency = AiConcurrency;
            s.Processing.MaxFileSizeMb = MaxFileSizeMb; s.Processing.FileStabilitySeconds = FileStabilitySeconds;
            s.Processing.DefaultScanIntervalMinutes = DefaultScanIntervalMinutes; s.Processing.GenerateThumbnails = GenerateThumbnails; s.Processing.ConvertOfficeToPdf = ConvertOfficeToPdf;
            s.Search.SemanticEnabled = SemanticEnabled; s.Search.FuzzyEnabled = FuzzyEnabled; s.Search.FuzzyThreshold = FuzzyThresholdPercent / 100.0;
            s.Search.PageSize = PageSize; s.Search.ChunkSize = ChunkSize; s.Search.ChunkOverlap = ChunkOverlap;
            s.Search.SemanticMinSimilarity = SemanticMinSimilarityPercent / 100.0; s.Search.SemanticTimeoutSeconds = SemanticTimeoutSeconds;
            s.Retention.ProcessingEventsDays = ProcessingEventsDays; s.Retention.FinishedJobsDays = FinishedJobsDays; s.Retention.AuditEventsDays = AuditEventsDays;
        }
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public InputModel Defaults { get; private set; } = new();
    public IReadOnlyList<string> InstalledLanguages { get; private set; } = [];
    public OllamaStatus? Ollama { get; private set; }
    public ResolvedModels? Models { get; private set; }
    public bool Paused { get; private set; }
    public int ChangedCount { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        Input = InputModel.From(settings);
        await LoadAsync(settings, ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var current = await settingsService.GetAsync(ct);
        Validate();
        if (!ModelState.IsValid)
        {
            await LoadAsync(current, ct);
            TempData["Error"] = "Bitte die markierten Eingaben prüfen.";
            return Page();
        }

        Input.OllamaUrl = OllamaClient.NormalizeBaseUrl(Input.OllamaUrl).TrimEnd('/');
        var before = InputModel.From(current);
        before.OllamaUrl = OllamaClient.NormalizeBaseUrl(before.OllamaUrl).TrimEnd('/');
        await settingsService.UpdateAsync(Input.ApplyTo, ct);
        if (!string.Equals(before.OllamaUrl, Input.OllamaUrl, StringComparison.Ordinal))
        {
            ollama.InvalidateCaches();
            resolver.Invalidate();
        }
        await notifier.SettingsChangedAsync(ct);
        var changes = Diff(before, Input);
        await audit.RecordAsync(AuditActions.SettingsChanged, "settings", "general", changes, ct: ct);
        TempData["Success"] = changes.Count == 0 ? "Keine Änderungen." : $"Einstellungen gespeichert ({changes.Count} Änderung{(changes.Count == 1 ? "" : "en")}).";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostResetAsync(CancellationToken ct)
    {
        var defaults = settingsService.Defaults();
        // Modellwahl und Pausenzustand bleiben erhalten – sie werden an anderer Stelle verwaltet.
        await settingsService.UpdateAsync(s => InputModel.From(defaults).ApplyTo(s), ct);
        ollama.InvalidateCaches();
        resolver.Invalidate();
        await notifier.SettingsChangedAsync(ct);
        await audit.RecordAsync(AuditActions.SettingsChanged, "settings", "general", new { reset = true }, ct: ct);
        TempData["Success"] = "Die allgemeinen Einstellungen wurden auf die Standardwerte zurückgesetzt.";
        return RedirectToPage();
    }

    /// <summary>Prüft eine eingegebene Ollama-Adresse, ohne sie zu speichern.</summary>
    public async Task<IActionResult> OnGetTestOllamaAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(OllamaClient.NormalizeBaseUrl(url), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new JsonResult(new { available = false, error = "Bitte eine gültige http(s)-Adresse angeben, z. B. http://host.docker.internal:11434" });
        var status = await ollama.ProbeAsync(url, ct);
        return new JsonResult(new { status.Available, status.Version, status.Error, status.BaseUrl });
    }

    public string DefaultHint(object? value) => value switch
    {
        bool b => b ? "Standard: an" : "Standard: aus",
        OcrMode mode => "Standard: " + OcrModeLabel(mode),
        null => string.Empty,
        _ => "Standard: " + string.Format(System.Globalization.CultureInfo.GetCultureInfo("de-DE"), "{0:#,0.##}", value),
    };

    public static string OcrModeLabel(OcrMode mode) => mode switch
    {
        OcrMode.Always => "immer",
        OcrMode.Never => "nie",
        _ => "automatisch",
    };

    private void Validate()
    {
        if (!Uri.TryCreate(OllamaClient.NormalizeBaseUrl(Input.OllamaUrl), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            ModelState.AddModelError("Input.OllamaUrl", "Bitte eine gültige http(s)-Adresse angeben.");
        if (!KeepAlivePattern().IsMatch(Input.KeepAlive?.Trim() ?? string.Empty))
            ModelState.AddModelError("Input.KeepAlive", "Format: Zahl mit Einheit, z. B. 30s, 5m, 1h; 0 = sofort entladen; -1 = dauerhaft.");
        if (!LanguagePattern().IsMatch(Input.OcrLanguages?.Trim() ?? string.Empty))
            ModelState.AddModelError("Input.OcrLanguages", "Tesseract-Sprachkürzel mit + verbinden, z. B. deu+eng.");
        if (Input.MaxContextWindow < Input.ContextWindow)
            ModelState.AddModelError("Input.MaxContextWindow", "Das maximale Kontextfenster muss mindestens so groß wie das Standardfenster sein.");
        if (Input.ChunkOverlap * 2 > Input.ChunkSize)
            ModelState.AddModelError("Input.ChunkOverlap", "Die Überlappung darf höchstens die Hälfte der Abschnittsgröße betragen.");
    }

    private async Task LoadAsync(DmsSettings settings, CancellationToken ct)
    {
        Defaults = InputModel.From(settingsService.Defaults());
        Paused = settings.Processing.Paused;
        ChangedCount = Diff(Defaults, InputModel.From(settings)).Count;
        Ollama = await ollama.GetStatusAsync(false, ct);
        Models = Ollama.Available ? await resolver.ResolveAsync(ct) : null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var capabilities = await db.WorkerStatuses.AsNoTracking().OrderByDescending(w => w.HeartbeatAt).Select(w => w.Capabilities).FirstOrDefaultAsync(ct);
        InstalledLanguages = ParseLanguages(capabilities);
    }

    private static IReadOnlyList<string> ParseLanguages(string? capabilities)
    {
        if (string.IsNullOrWhiteSpace(capabilities)) return [];
        try
        {
            using var json = JsonDocument.Parse(capabilities);
            return json.RootElement.TryGetProperty("tesseractLanguages", out var languages) && languages.ValueKind == JsonValueKind.Array
                ? languages.EnumerateArray().Select(l => l.GetString()).OfType<string>().Where(l => l != "osd").Order().ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static Dictionary<string, object?> Diff(InputModel before, InputModel after)
    {
        var changes = new Dictionary<string, object?>();
        foreach (var property in typeof(InputModel).GetProperties())
        {
            var a = property.GetValue(before);
            var b = property.GetValue(after);
            if (!Equals(a, b)) changes[property.Name] = b;
        }
        return changes;
    }

    [GeneratedRegex(@"^(-1|0|\d{1,5}(ms|s|m|h)?)$")]
    private static partial Regex KeepAlivePattern();

    [GeneratedRegex(@"^[a-z_]{3,}(\+[a-z_]{3,})*$")]
    private static partial Regex LanguagePattern();
}
