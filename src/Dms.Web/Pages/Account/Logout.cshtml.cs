using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages.Account;

public sealed class LogoutModel(SignInManager<AppUser> signIn, AuditService audit) : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated == true) await audit.RecordAsync(AuditActions.Logout, ct: ct);
        await signIn.SignOutAsync();
        return RedirectToPage("/Account/Login");
    }
}
