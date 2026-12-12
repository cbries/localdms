using System.ComponentModel.DataAnnotations;
using Dms.Core.Domain;
using Dms.Core.Security;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dms.Web.Pages;

public sealed class SetupModel(
    UserManager<AppUser> users,
    SignInManager<AppUser> signIn,
    SetupState setup,
    SetupToken setupToken,
    SettingsService settingsService,
    OllamaClient ollama,
    IOptions<StorageOptions> storage,
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    AuditService audit,
    Notifier notifier,
    ILogger<SetupModel> logger) : PageModel
{
    public sealed class InputModel
    {
        [Required(ErrorMessage = "Bitte einen Anzeigenamen angeben."), StringLength(80)]
        [Display(Name = "Anzeigename")]
        public string DisplayName { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte einen Benutzernamen angeben."), StringLength(64, MinimumLength = 3, ErrorMessage = "Der Benutzername muss 3–64 Zeichen lang sein.")]
        [RegularExpression("^[A-Za-z0-9._@-]+$", ErrorMessage = "Erlaubt sind Buchstaben, Ziffern sowie . _ @ -")]
        [Display(Name = "Benutzername")]
        public string UserName { get; set; } = "admin";

        [Required(ErrorMessage = "Bitte ein Passwort angeben."), DataType(DataType.Password)]
        [Display(Name = "Passwort")]
        public string Password { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte das Passwort wiederholen."), DataType(DataType.Password), Compare(nameof(Password), ErrorMessage = "Die Passwörter stimmen nicht überein.")]
        [Display(Name = "Passwort wiederholen")]
        public string ConfirmPassword { get; set; } = string.Empty;

        public List<string> SourceRoots { get; set; } = [];
        public bool AiEnabled { get; set; } = true;
        public string? TextModel { get; set; }
        public string? EmbeddingModel { get; set; }
    }

    public sealed record FolderOption(string Path, string Name, bool Exists, int Entries);

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>Einrichtungscode aus dem Link (<c>/Setup?token=…</c>) bzw. dem Eingabefeld.</summary>
    [BindProperty(SupportsGet = true, Name = "token")]
    public string? Code { get; set; }

    public bool CodeAccepted { get; private set; }
    public string? CodeError { get; private set; }

    public IReadOnlyList<FolderOption> Folders { get; private set; } = [];
    public string InboxPath => storage.Value.Inbox;
    public OllamaStatus? Ollama { get; private set; }
    public IReadOnlyList<OllamaModelDetails> Models { get; private set; } = [];
    public ModelRecommendation? Recommendation { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await setup.IsCompletedAsync(ct)) return RedirectToPage("/Index");
        if (!CheckCode()) return Page();
        await LoadAsync(ct);
        Input.SourceRoots = Folders.Where(f => f.Exists).Select(f => f.Path).ToList();
        Input.TextModel = Recommendation?.Text;
        Input.EmbeddingModel = Recommendation?.Embedding;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await setup.Lock.WaitAsync(ct);
        try
        {
            if (await setup.IsCompletedAsync(ct)) return RedirectToPage("/Index");
            if (!CheckCode())
            {
                ModelState.Clear();
                return Page();
            }
            await LoadAsync(ct);
            if (!ModelState.IsValid) return Page();

            var allowed = Folders.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            var roots = Input.SourceRoots.Where(allowed.Contains).Distinct(StringComparer.Ordinal).ToList();

            var user = new AppUser { UserName = Input.UserName.Trim(), DisplayName = Input.DisplayName.Trim(), Theme = "system" };
            var result = await users.CreateAsync(user, Input.Password);
            if (!result.Succeeded)
            {
                foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
                return Page();
            }
            await users.AddToRoleAsync(user, Roles.Admin);

            await settingsService.UpdateAsync(s =>
            {
                s.Ai.Enabled = Input.AiEnabled;
                if (!string.IsNullOrWhiteSpace(Input.TextModel) && Models.Any(m => m.Name == Input.TextModel))
                {
                    s.Ollama.ClassificationModel = Input.TextModel;
                    s.Ollama.ChatModel = string.Empty;
                    s.Ollama.ExtractionModel = string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(Input.EmbeddingModel) && Models.Any(m => m.Name == Input.EmbeddingModel))
                    s.Ollama.EmbeddingModel = Input.EmbeddingModel;
            }, ct);

            var settings = await settingsService.GetAsync(ct);
            var created = new List<DocumentSource>();
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                foreach (var root in roots)
                {
                    if (await db.Sources.AnyAsync(s => s.RootPath == root, ct)) continue;
                    created.Add(new DocumentSource
                    {
                        Name = string.IsNullOrEmpty(Path.GetFileName(root.TrimEnd('/'))) ? "Archiv" : "Archiv " + Path.GetFileName(root.TrimEnd('/')),
                        Kind = SourceKind.Reference,
                        RootPath = root,
                        Enabled = true,
                        Recursive = true,
                        WatchChanges = true,
                        ScanIntervalMinutes = settings.Processing.DefaultScanIntervalMinutes,
                    });
                }
                db.Sources.AddRange(created);
                await db.SaveChangesAsync(ct);
            }
            // Sofort einlesen statt auf den nächsten Planungslauf des Workers zu warten.
            if (created.Count > 0)
            {
                await queue.EnqueueManyAsync(created.Select(source => new EnqueueRequest(JobType.ScanSource, SourceId: source.Id,
                    Priority: JobPriority.Manual, Payload: new JobPayload { FullScan = true })).ToList(), ct);
            }

            setup.MarkCompleted();
            setupToken.Retire();
            await notifier.SettingsChangedAsync(ct);
            await notifier.NotifyAsync(Channels.Settings, "sources", ct);
            await audit.RecordAsync(AuditActions.Setup, "user", user.Id.ToString(), new { user.UserName, sources = roots, Input.AiEnabled },
                new AuditActor(user.Id, user.UserName, HttpContext.Connection.RemoteIpAddress?.ToString()), ct);
            logger.LogInformation("Ersteinrichtung abgeschlossen: Administrator {User}, {Count} Quelle(n).", user.UserName, roots.Count);

            await signIn.SignInAsync(user, isPersistent: true);
            TempData["Success"] = roots.Count > 0
                ? "Willkommen! Die Einrichtung ist abgeschlossen – Ihre Ordner werden jetzt im Hintergrund eingelesen."
                : "Willkommen! Die Einrichtung ist abgeschlossen. Laden Sie Dokumente hoch oder legen Sie unter Einstellungen → Quellen Ordner an.";
            return RedirectToPage("/Index");
        }
        finally
        {
            setup.Lock.Release();
        }
    }

    private bool CheckCode()
    {
        CodeAccepted = setupToken.Validate(Code);
        if (!CodeAccepted && !string.IsNullOrWhiteSpace(Code))
        {
            CodeError = "Dieser Einrichtungscode ist nicht gültig. Bitte prüfen Sie die Eingabe.";
            logger.LogWarning("Ersteinrichtung: ungültiger Einrichtungscode von {Ip}.", HttpContext.Connection.RemoteIpAddress);
        }
        return CodeAccepted;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var inbox = PathGuard.NormalizeRoot(storage.Value.Inbox);
        Folders = storage.Value.EffectiveSourceRoots
            .Select(PathGuard.NormalizeRoot)
            .Where(r => !string.Equals(r, inbox, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Select(r =>
            {
                var exists = Directory.Exists(r);
                var entries = 0;
                if (exists)
                {
                    try { entries = Directory.EnumerateFileSystemEntries(r).Take(1000).Count(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
                }
                return new FolderOption(r, r, exists, entries);
            })
            .ToList();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Ollama = await ollama.GetStatusAsync(true, timeout.Token);
            if (Ollama.Available)
            {
                Models = await ollama.ListModelDetailsAsync(timeout.Token);
                var settings = await settingsService.GetAsync(ct);
                Recommendation = ModelRecommender.Recommend(Models, settings.Ollama.PreferredModels, settings.Ollama.PreferredEmbeddingModels);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Ollama-Status während der Einrichtung nicht ermittelbar.");
        }
    }
}
