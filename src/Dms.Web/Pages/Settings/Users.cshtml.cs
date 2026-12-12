using System.ComponentModel.DataAnnotations;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Settings;

public sealed class UsersModel(UserManager<AppUser> users, AuditService audit, TimeProvider time, ILogger<UsersModel> logger) : PageModel
{
    public sealed class CreateInput
    {
        [Required(ErrorMessage = "Bitte einen Anzeigenamen angeben."), StringLength(80)]
        public string DisplayName { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte einen Benutzernamen angeben."), StringLength(64, MinimumLength = 3, ErrorMessage = "Der Benutzername muss 3–64 Zeichen lang sein.")]
        [RegularExpression("^[A-Za-z0-9._@-]+$", ErrorMessage = "Erlaubt sind Buchstaben, Ziffern sowie . _ @ -")]
        public string UserName { get; set; } = string.Empty;

        public string Role { get; set; } = Roles.User;

        [Required(ErrorMessage = "Bitte ein Passwort angeben."), DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte das Passwort wiederholen."), DataType(DataType.Password), Compare(nameof(Password), ErrorMessage = "Die Passwörter stimmen nicht überein.")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public sealed class UpdateInput
    {
        [Required(ErrorMessage = "Bitte einen Anzeigenamen angeben."), StringLength(80)]
        public string DisplayName { get; set; } = string.Empty;

        public string Role { get; set; } = Roles.User;
    }

    public sealed class PasswordInput
    {
        [Required(ErrorMessage = "Bitte ein neues Passwort angeben."), DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;

        [Required(ErrorMessage = "Bitte das Passwort wiederholen."), DataType(DataType.Password), Compare(nameof(Password), ErrorMessage = "Die Passwörter stimmen nicht überein.")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public sealed record UserRow(AppUser User, string Role, bool Locked, bool IsSelf);

    public IReadOnlyList<UserRow> Users { get; private set; } = [];
    public bool ShowCreate { get; private set; }
    public UserRow? Editing { get; private set; }
    public CreateInput Create { get; private set; } = new();
    public UpdateInput Update { get; private set; } = new();
    public int MinPasswordLength => users.Options.Password.RequiredLength;

    public static IReadOnlyList<(string Role, string Label, string Description)> RoleOptions { get; } =
    [
        (Roles.Admin, "Administrator", "Vollzugriff inkl. Einstellungen, Quellen, Modellen und Benutzern."),
        (Roles.User, "Benutzer", "Dokumente hochladen, bearbeiten, prüfen und löschen; Katalog pflegen."),
        (Roles.Reader, "Leser", "Nur suchen, ansehen, herunterladen und den Assistenten nutzen."),
    ];

    public static string RoleLabel(string role) => RoleOptions.FirstOrDefault(r => r.Role == role).Label ?? role;

    public async Task<IActionResult> OnGetAsync(bool create, Guid? edit)
    {
        await LoadAsync();
        if (create) ShowCreate = true;
        else if (edit is { } id)
        {
            Editing = Users.FirstOrDefault(u => u.User.Id == id);
            if (Editing is null) return RedirectToPage();
            Update = new UpdateInput { DisplayName = Editing.User.DisplayName ?? Editing.User.UserName ?? string.Empty, Role = Editing.Role };
        }
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync([Bind(Prefix = "Create")] CreateInput input)
    {
        Create = input;
        if (!Roles.All.Contains(input.Role)) ModelState.AddModelError("Create.Role", "Ungültige Rolle.");
        if (ModelState.IsValid)
        {
            var user = new AppUser { UserName = input.UserName.Trim(), DisplayName = input.DisplayName.Trim(), Theme = "system", CreatedAt = time.GetUtcNow() };
            var result = await users.CreateAsync(user, input.Password);
            if (result.Succeeded)
            {
                await users.AddToRoleAsync(user, input.Role);
                await audit.RecordAsync(AuditActions.UserCreated, "user", user.Id.ToString(), new { user.UserName, user.DisplayName, input.Role });
                logger.LogInformation("Benutzer {User} mit Rolle {Role} angelegt.", user.UserName, input.Role);
                TempData["Success"] = $"Benutzer „{user.UserName}“ angelegt. Bitte das Passwort sicher übermitteln – es wird nicht erneut angezeigt.";
                return RedirectToPage();
            }
            foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
        }
        await LoadAsync();
        ShowCreate = true;
        return Page();
    }

    public async Task<IActionResult> OnPostUpdateAsync(Guid id, [Bind(Prefix = "Update")] UpdateInput input)
    {
        Update = input;
        await LoadAsync();
        Editing = Users.FirstOrDefault(u => u.User.Id == id);
        if (Editing is null) return RedirectToPage();
        if (!Roles.All.Contains(input.Role)) ModelState.AddModelError("Update.Role", "Ungültige Rolle.");
        if (Editing.Role == Roles.Admin && input.Role != Roles.Admin)
        {
            if (Editing.IsSelf) ModelState.AddModelError("Update.Role", "Sie können sich die Administratorrolle nicht selbst entziehen.");
            else if (ActiveAdminCount() <= 1) ModelState.AddModelError("Update.Role", "Es muss mindestens ein aktiver Administrator bleiben.");
        }
        if (!ModelState.IsValid) return Page();

        var user = Editing.User;
        user.DisplayName = input.DisplayName.Trim();
        var result = await users.UpdateAsync(user);
        if (result.Succeeded && input.Role != Editing.Role)
        {
            var current = await users.GetRolesAsync(user);
            result = await users.RemoveFromRolesAsync(user, current);
            if (result.Succeeded) result = await users.AddToRoleAsync(user, input.Role);
            // Neue Rechte gelten nach erneuter Anmeldung; bestehende Sitzungen werden binnen weniger Minuten ungültig.
            if (result.Succeeded && !Editing.IsSelf) await users.UpdateSecurityStampAsync(user);
        }
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
            return Page();
        }
        await audit.RecordAsync(AuditActions.UserUpdated, "user", id.ToString(), new { user.UserName, user.DisplayName, Role = input.Role, PreviousRole = Editing.Role });
        TempData["Success"] = input.Role != Editing.Role
            ? $"„{user.UserName}“ gespeichert. Die neue Rolle „{RoleLabel(input.Role)}“ gilt ab der nächsten Anmeldung (bestehende Sitzungen enden automatisch)."
            : $"„{user.UserName}“ gespeichert.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync(Guid id, [Bind(Prefix = "Pwd")] PasswordInput input)
    {
        await LoadAsync();
        Editing = Users.FirstOrDefault(u => u.User.Id == id);
        if (Editing is null) return RedirectToPage();
        Update = new UpdateInput { DisplayName = Editing.User.DisplayName ?? string.Empty, Role = Editing.Role };
        if (!ModelState.IsValid) return Page();

        var user = Editing.User;
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, input.Password);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) ModelState.AddModelError("Pwd.Password", error.Description);
            return Page();
        }
        if (await users.IsLockedOutAsync(user)) await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await audit.RecordAsync(AuditActions.PasswordChanged, "user", id.ToString(), new { user.UserName, byAdmin = true });
        TempData["Success"] = Editing.IsSelf
            ? "Ihr Passwort wurde geändert."
            : $"Das Passwort von „{user.UserName}“ wurde neu gesetzt. Bestehende Sitzungen dieses Benutzers enden automatisch.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostLockAsync(Guid id, bool locked)
    {
        await LoadAsync();
        var row = Users.FirstOrDefault(u => u.User.Id == id);
        if (row is null) return RedirectToPage();
        if (locked && row.IsSelf)
        {
            TempData["Error"] = "Sie können Ihr eigenes Konto nicht sperren.";
            return RedirectToPage();
        }
        if (locked && row.Role == Roles.Admin && !row.Locked && ActiveAdminCount() <= 1)
        {
            TempData["Error"] = "Der letzte aktive Administrator kann nicht gesperrt werden.";
            return RedirectToPage();
        }
        var user = row.User;
        await users.SetLockoutEnabledAsync(user, true);
        await users.SetLockoutEndDateAsync(user, locked ? DateTimeOffset.MaxValue : null);
        if (!locked) await users.ResetAccessFailedCountAsync(user);
        else await users.UpdateSecurityStampAsync(user);
        await audit.RecordAsync(AuditActions.UserUpdated, "user", id.ToString(), new { user.UserName, locked });
        TempData["Success"] = locked
            ? $"„{user.UserName}“ ist gesperrt. Laufende Sitzungen enden innerhalb weniger Minuten."
            : $"„{user.UserName}“ ist entsperrt.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id)
    {
        await LoadAsync();
        var row = Users.FirstOrDefault(u => u.User.Id == id);
        if (row is null) return RedirectToPage();
        if (row.IsSelf)
        {
            TempData["Error"] = "Sie können Ihr eigenes Konto nicht löschen.";
            return RedirectToPage();
        }
        if (row.Role == Roles.Admin && !row.Locked && ActiveAdminCount() <= 1)
        {
            TempData["Error"] = "Der letzte aktive Administrator kann nicht gelöscht werden.";
            return RedirectToPage();
        }
        var result = await users.DeleteAsync(row.User);
        if (!result.Succeeded)
        {
            TempData["Error"] = string.Join(" ", result.Errors.Select(e => e.Description));
            return RedirectToPage();
        }
        await audit.RecordAsync(AuditActions.UserDeleted, "user", id.ToString(), new { row.User.UserName });
        logger.LogInformation("Benutzer {User} gelöscht.", row.User.UserName);
        TempData["Success"] = $"Benutzer „{row.User.UserName}“ gelöscht. Seine Dokumente und Änderungen bleiben erhalten.";
        return RedirectToPage();
    }

    private int ActiveAdminCount() => Users.Count(u => u.Role == Roles.Admin && !u.Locked);

    private async Task LoadAsync()
    {
        var selfId = users.GetUserId(User);
        // Verfolgte Instanzen (Kontext des UserManagers), damit Änderungen direkt gespeichert werden können.
        var list = await users.Users.OrderBy(u => u.UserName).ToListAsync();
        var now = time.GetUtcNow();
        var rows = new List<UserRow>(list.Count);
        foreach (var user in list)
        {
            var roles = await users.GetRolesAsync(user);
            var role = roles.Contains(Roles.Admin) ? Roles.Admin : roles.Contains(Roles.User) ? Roles.User : roles.FirstOrDefault() ?? Roles.Reader;
            rows.Add(new UserRow(user, role, user.LockoutEnd is { } end && end > now, string.Equals(user.Id.ToString(), selfId, StringComparison.OrdinalIgnoreCase)));
        }
        Users = rows;
    }
}
