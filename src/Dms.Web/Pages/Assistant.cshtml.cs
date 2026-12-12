using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages;

public sealed class AssistantModel(IDbContextFactory<DmsDbContext> dbFactory, SettingsService settingsService, ModelResolver resolver) : PageModel
{
    public const int MaxScopeDocuments = AssistantService.MaxScopeDocuments;

    public sealed record ScopeDocument(Guid Id, string Title);

    public IReadOnlyList<ScopeDocument> Scope { get; private set; } = [];
    public string? Question { get; private set; }
    public bool AiEnabled { get; private set; }
    public bool SemanticEnabled { get; private set; }
    public string ChatModel { get; private set; } = string.Empty;
    public int DocumentCount { get; private set; }
    public int EmbeddedCount { get; private set; }

    public static readonly (string Icon, string Text)[] Examples =
    [
        ("fa-calculator", "Wie viel habe ich letztes Jahr für Strom bezahlt?"),
        ("fa-hashtag", "Wie viele Rechnungen habe ich dieses Jahr erhalten?"),
        ("fa-file-signature", "Welche Kündigungsfrist hat mein Mietvertrag?"),
        ("fa-screwdriver-wrench", "Welche Handwerkerleistungen sind steuerlich relevant?"),
        ("fa-shield-halved", "Welche Versicherungen habe ich und was kosten sie?"),
        ("fa-calendar-check", "Welche Verträge laufen bald aus?"),
    ];

    public async Task OnGetAsync(string? ids, string? q, CancellationToken ct)
    {
        Question = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var settings = await settingsService.GetAsync(ct);
        AiEnabled = settings.Ai.Enabled;
        SemanticEnabled = settings.Ai.Enabled && settings.Search.SemanticEnabled;
        // Das tatsächlich genutzte Modell (bei "Automatisch" das per Präferenzliste gewählte), nicht der Einstellungswert.
        if (AiEnabled) ChatModel = (await resolver.ResolveAsync(ct)).Chat ?? string.Empty;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var requested = (ids ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(MaxScopeDocuments).ToList();
        if (requested.Count > 0)
        {
            Scope = await db.Documents.AsNoTracking().Where(d => requested.Contains(d.Id) && d.DeletedAt == null)
                .OrderBy(d => d.Title).Select(d => new ScopeDocument(d.Id, d.Title)).ToListAsync(ct);
        }
        DocumentCount = await db.Documents.CountAsync(d => d.DeletedAt == null, ct);
        EmbeddedCount = await db.Documents.CountAsync(d => d.DeletedAt == null && d.EmbeddingStatus == AiStatus.Completed, ct);
    }
}
