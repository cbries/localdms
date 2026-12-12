using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages;

[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
[IgnoreAntiforgeryToken]
public sealed class ErrorModel : PageModel
{
    public int Code { get; private set; } = 500;
    public string? RequestId { get; private set; }

    public string Heading => Code switch
    {
        404 => "Seite nicht gefunden",
        403 => "Kein Zugriff",
        400 => "Ungültige Anfrage",
        429 => "Zu viele Anfragen",
        503 => "Dienst nicht verfügbar",
        _ => "Ein Fehler ist aufgetreten",
    };

    public string Message => Code switch
    {
        404 => "Die angeforderte Seite oder das Dokument existiert nicht (mehr). Vielleicht wurde es in den Papierkorb verschoben.",
        403 => "Für diese Aktion fehlt Ihnen die Berechtigung.",
        400 => "Die Anfrage war unvollständig oder abgelaufen. Bitte laden Sie die Seite neu und versuchen Sie es erneut.",
        429 => "Bitte warten Sie einen Moment und versuchen Sie es dann erneut.",
        503 => "Der Dienst startet gerade oder die Datenbank ist nicht erreichbar.",
        _ => "Der Fehler wurde protokolliert. Details finden Sie unter Verarbeitung → Protokoll.",
    };

    public void OnGet(int? code) => Load(code);
    public void OnPost(int? code) => Load(code);

    private void Load(int? code)
    {
        Code = code is >= 400 and < 600 ? code.Value : 500;
        RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier;
    }
}
