using System.ComponentModel.DataAnnotations;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages.Account;

public sealed class ProfileModel(UserManager<AppUser> users, SignInManager<AppUser> signIn, AuditService audit) : PageModel
{
    public sealed class ProfileInput
    {
        [Required(ErrorMessage = "Bitte einen Anzeigenamen angeben."), StringLength(80)]
        [Display(Name = "Anzeigename")]
        public string DisplayName { get; set; } = string.Empty;

        [EmailAddress(ErrorMessage = "Ungültige E-Mail-Adresse."), StringLength(200)]
        [Display(Name = "E-Mail (optional)")]
        public string? Email { get; set; }

        [Display(Name = "Farbschema")]
        public string Theme { get; set; } = "system";
    }

    public sealed class PasswordInput
    {
        [Required(ErrorMessage = "Bitte das aktuelle Passwort eingeben."), DataType(DataType.Password)]
        [Display(Name = "Aktuelles Passwort")]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte ein neues Passwort eingeben."), DataType(DataType.Password)]
        [Display(Name = "Neues Passwort")]
        public string NewPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte das neue Passwort wiederholen."), DataType(DataType.Password), Compare(nameof(NewPassword), ErrorMessage = "Die Passwörter stimmen nicht überein.")]
        [Display(Name = "Neues Passwort wiederholen")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    [BindProperty] public ProfileInput Profile { get; set; } = new();
    [BindProperty] public PasswordInput Password { get; set; } = new();

    public AppUser? CurrentUser { get; private set; }
    public IList<string> UserRoles { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync()) return Challenge();
        Profile = new ProfileInput { DisplayName = CurrentUser!.DisplayName ?? CurrentUser.UserName ?? string.Empty, Email = CurrentUser.Email, Theme = CurrentUser.Theme };
        return Page();
    }

    public async Task<IActionResult> OnPostProfileAsync(CancellationToken ct)
    {
        if (!await LoadAsync()) return Challenge();
        foreach (var key in ModelState.Keys.Where(k => k.StartsWith("Password.", StringComparison.Ordinal)).ToList()) ModelState.Remove(key);
        if (!ModelState.IsValid) return Page();
        var user = CurrentUser!;
        user.DisplayName = Profile.DisplayName.Trim();
        user.Theme = Profile.Theme is "light" or "dark" ? Profile.Theme : "system";
        user.Email = string.IsNullOrWhiteSpace(Profile.Email) ? null : Profile.Email.Trim();
        var result = await users.UpdateAsync(user);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
            return Page();
        }
        await signIn.RefreshSignInAsync(user);
        await audit.RecordAsync(AuditActions.UserUpdated, "user", user.Id.ToString(), new { self = true }, ct: ct);
        TempData["Success"] = "Profil gespeichert.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync(CancellationToken ct)
    {
        if (!await LoadAsync()) return Challenge();
        foreach (var key in ModelState.Keys.Where(k => k.StartsWith("Profile.", StringComparison.Ordinal)).ToList()) ModelState.Remove(key);
        Profile = new ProfileInput { DisplayName = CurrentUser!.DisplayName ?? string.Empty, Email = CurrentUser.Email, Theme = CurrentUser.Theme };
        if (!ModelState.IsValid) return Page();
        var result = await users.ChangePasswordAsync(CurrentUser, Password.CurrentPassword, Password.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
            return Page();
        }
        await signIn.RefreshSignInAsync(CurrentUser);
        await audit.RecordAsync(AuditActions.PasswordChanged, "user", CurrentUser.Id.ToString(), new { self = true }, ct: ct);
        TempData["Success"] = "Passwort geändert.";
        return RedirectToPage();
    }

    private async Task<bool> LoadAsync()
    {
        CurrentUser = await users.GetUserAsync(User);
        if (CurrentUser is null) return false;
        UserRoles = await users.GetRolesAsync(CurrentUser);
        return true;
    }
}
