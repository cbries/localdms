using System.ComponentModel.DataAnnotations;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages.Account;

public sealed class LoginModel(SignInManager<AppUser> signIn, UserManager<AppUser> users, AuditService audit, ILogger<LoginModel> logger) : PageModel
{
    public const string UnknownUserName = "(unbekannter Benutzername)";

    public sealed class InputModel
    {
        [Required(ErrorMessage = "Bitte den Benutzernamen eingeben.")]
        [Display(Name = "Benutzername")]
        public string UserName { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte das Passwort eingeben."), DataType(DataType.Password)]
        [Display(Name = "Passwort")]
        public string Password { get; set; } = string.Empty;

        [Display(Name = "Angemeldet bleiben")]
        public bool RememberMe { get; set; } = true;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(SafeReturnUrl);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid) return Page();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var result = await signIn.PasswordSignInAsync(Input.UserName.Trim(), Input.Password, Input.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            var user = await users.FindByNameAsync(Input.UserName.Trim());
            if (user is not null)
            {
                user.LastLoginAt = DateTimeOffset.UtcNow;
                await users.UpdateAsync(user);
                await audit.RecordAsync(AuditActions.Login, "user", user.Id.ToString(), null, new AuditActor(user.Id, user.UserName, ip), ct);
            }
            return LocalRedirect(SafeReturnUrl);
        }

        // Unbekannte Namen werden nicht protokolliert: Oft ist es ein versehentlich ins Namensfeld getipptes Passwort.
        var known = await users.FindByNameAsync(Input.UserName.Trim());
        var userName = known?.UserName ?? UnknownUserName;
        await audit.RecordAsync(AuditActions.LoginFailed, "user", known?.Id.ToString(), new { userName, lockedOut = result.IsLockedOut },
            new AuditActor(null, userName, ip), ct);
        logger.LogWarning("Fehlgeschlagene Anmeldung für {User} von {Ip}.", userName, ip);
        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? "Zu viele Fehlversuche – das Konto ist für einige Minuten gesperrt."
            : result.IsNotAllowed ? "Dieses Konto ist nicht freigeschaltet." : "Benutzername oder Passwort ist falsch.");
        return Page();
    }

    private string SafeReturnUrl => !string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) && !ReturnUrl.StartsWith("/Account/Log", StringComparison.OrdinalIgnoreCase) ? ReturnUrl : "/";
}
