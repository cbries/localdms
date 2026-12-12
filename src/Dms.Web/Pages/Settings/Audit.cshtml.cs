using System.Globalization;
using System.Text;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Settings;

public sealed class AuditModel(AuditService audit, IDbContextFactory<DmsDbContext> dbFactory) : PageModel
{
    public const int MaxExportRows = 50_000;

    public static IReadOnlyList<(string Prefix, string Label)> Groups { get; } =
    [
        ("auth.", "Anmeldung"),
        ("user.", "Benutzer"),
        ("document.", "Dokumente"),
        ("source.", "Quellen"),
        ("settings.", "Einstellungen"),
        ("model.", "KI-Modelle"),
        ("catalog.", "Katalog"),
        ("rule.", "Korrekturregeln"),
        ("jobs.", "Verarbeitung"),
        ("export.", "Exporte"),
    ];

    private static readonly Dictionary<string, string> ActionLabels = new(StringComparer.Ordinal)
    {
        [AuditActions.Login] = "Anmeldung",
        [AuditActions.LoginFailed] = "Anmeldung fehlgeschlagen",
        [AuditActions.Logout] = "Abmeldung",
        [AuditActions.Setup] = "Ersteinrichtung",
        [AuditActions.UserCreated] = "Benutzer angelegt",
        [AuditActions.UserUpdated] = "Benutzer geändert",
        [AuditActions.UserDeleted] = "Benutzer gelöscht",
        [AuditActions.PasswordChanged] = "Passwort geändert",
        [AuditActions.DocumentUploaded] = "Dokument hochgeladen",
        [AuditActions.DocumentUpdated] = "Dokument bearbeitet",
        [AuditActions.DocumentDeleted] = "In den Papierkorb",
        [AuditActions.DocumentRestored] = "Wiederhergestellt",
        [AuditActions.DocumentPurged] = "Endgültig gelöscht",
        [AuditActions.DocumentDownloaded] = "Heruntergeladen",
        [AuditActions.DocumentReprocessed] = "Neu verarbeitet",
        [AuditActions.SourceCreated] = "Quelle angelegt",
        [AuditActions.SourceUpdated] = "Quelle geändert",
        [AuditActions.SourceDeleted] = "Quelle entfernt",
        [AuditActions.SourceScanned] = "Scan gestartet",
        [AuditActions.SettingsChanged] = "Einstellungen geändert",
        [AuditActions.ModelPulled] = "Modell geladen",
        [AuditActions.ModelChanged] = "Modellwahl geändert",
        [AuditActions.ExportCreated] = "Export erstellt",
        [AuditActions.JobsChanged] = "Verarbeitung gesteuert",
        [AuditActions.CatalogChanged] = "Katalog geändert",
        [AuditActions.RuleChanged] = "Regel geändert",
    };

    [BindProperty(SupportsGet = true, Name = "action")] public string? ActionFilter { get; set; }
    [BindProperty(SupportsGet = true, Name = "user")] public string? UserFilter { get; set; }
    [BindProperty(SupportsGet = true, Name = "entity")] public string? Entity { get; set; }
    public int PageNumber { get; private set; } = 1;

    public AuditPage Result { get; private set; } = new([], 0, 1, 50);
    public int PageCount => Math.Max(1, (int)Math.Ceiling(Result.Total / (double)Result.PageSize));
    public bool Filtered => !string.IsNullOrWhiteSpace(ActionFilter) || !string.IsNullOrWhiteSpace(UserFilter) || !string.IsNullOrWhiteSpace(Entity);

    public static string Label(string action) => ActionLabels.TryGetValue(action, out var label) ? label : action;

    public static string Css(string action) => action switch
    {
        AuditActions.LoginFailed or AuditActions.DocumentPurged or AuditActions.UserDeleted or AuditActions.SourceDeleted => "badge-red",
        _ when action.StartsWith("auth.", StringComparison.Ordinal) => "badge-gray",
        _ when action.StartsWith("document.", StringComparison.Ordinal) => "badge-blue",
        _ when action.StartsWith("settings.", StringComparison.Ordinal) || action.StartsWith("model.", StringComparison.Ordinal) => "badge-purple",
        _ when action.StartsWith("user.", StringComparison.Ordinal) => "badge-yellow",
        _ => "badge-green",
    };

    /// <summary>Verlinkt das betroffene Objekt, sofern es eine Detailseite hat.</summary>
    public static string? EntityLink(AuditEvent e) => e.EntityType switch
    {
        "document" when Guid.TryParse(e.EntityId, out var id) => $"/Documents/Details/{id}",
        "source" when Guid.TryParse(e.EntityId, out var sid) => $"/Settings/Sources?edit={sid}#editor",
        "user" when Guid.TryParse(e.EntityId, out var uid) => $"/Settings/Users?edit={uid}#edit",
        _ => null,
    };

    // „page“ ist bei Razor Pages auch ein Routenwert – daher ausdrücklich aus der Abfrage lesen.
    public async Task OnGetAsync([FromQuery] int? page, CancellationToken ct)
    {
        PageNumber = Math.Max(1, page ?? 1);
        Result = await audit.ListAsync(new AuditQuery(PageNumber, 50, Normalize(ActionFilter), Normalize(UserFilter), Normalize(Entity)), ct);
        if (Result.Items.Count == 0 && PageNumber > 1 && Result.Total > 0)
        {
            PageNumber = 1;
            Result = await audit.ListAsync(new AuditQuery(1, 50, Normalize(ActionFilter), Normalize(UserFilter), Normalize(Entity)), ct);
        }
    }

    /// <summary>CSV-Export (Semikolon, UTF-8 mit BOM – öffnet direkt in Excel/LibreOffice) mit den aktuellen Filtern.</summary>
    public async Task<IActionResult> OnGetCsvAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var items = db.AuditEvents.AsNoTracking();
        if (Normalize(ActionFilter) is { } action) items = items.Where(a => a.Action.StartsWith(action));
        if (Normalize(UserFilter) is { } user) items = items.Where(a => a.UserName != null && EF.Functions.ILike(a.UserName, "%" + user + "%"));
        if (Normalize(Entity) is { } entity) items = items.Where(a => a.EntityId == entity);
        var rows = await items.OrderByDescending(a => a.Timestamp).ThenByDescending(a => a.Id).Take(MaxExportRows).ToListAsync(ct);
        var csv = new StringBuilder("Zeitpunkt;Benutzer;Aktion;Bezeichnung;Objekttyp;Objekt;IP-Adresse;Details\r\n");
        foreach (var e in rows)
        {
            csv.AppendJoin(';', [
                e.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Escape(e.UserName), e.Action, Escape(Label(e.Action)),
                Escape(e.EntityType), Escape(e.EntityId), Escape(e.IpAddress), Escape(e.Details),
            ]).Append("\r\n");
        }
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"aenderungsprotokoll-{DateTime.Now:yyyyMMdd-HHmm}.csv");
    }

    public string PageUrl(int page)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(ActionFilter)) query.Add("action=" + Uri.EscapeDataString(ActionFilter));
        if (!string.IsNullOrWhiteSpace(UserFilter)) query.Add("user=" + Uri.EscapeDataString(UserFilter));
        if (!string.IsNullOrWhiteSpace(Entity)) query.Add("entity=" + Uri.EscapeDataString(Entity));
        if (page > 1) query.Add("page=" + page.ToString(CultureInfo.InvariantCulture));
        return "/Settings/Audit" + (query.Count > 0 ? "?" + string.Join('&', query) : string.Empty);
    }

    public string CsvUrl() => PageUrl(1) + (PageUrl(1).Contains('?') ? "&" : "?") + "handler=Csv";

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Maskiert Felder nach RFC 4180 und entschärft Formel-Präfixe (CSV-Injection).</summary>
    internal static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
