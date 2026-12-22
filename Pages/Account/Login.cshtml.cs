using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Localization;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

public sealed class LoginModel(AcreDb db, SignInManager<IdentityUser> signIn, AuditLog audit, SiteDefaults defaults, Ui ui) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(254, ErrorMessage = "val.length"), Display(Name = "field.email")] public string Email { get; set; } = "";
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password")] public string Password { get; set; } = "";

    public IActionResult OnGet() => !defaults.Configured ? RedirectToPage("/Setup") : User.Role() is not null ? Finish() : Page();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid) return Page();
        var result = await signIn.PasswordSignInAsync(Email, Password, isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
            return RedirectToPage("./Verify", new { ReturnUrl });
        var known = await signIn.UserManager.FindByEmailAsync(Email);
        if (result.Succeeded)
        {
            audit.Record(known!.Id, AdministratorService.SignIn, known.Email ?? known.Id, clientIp: NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
            await db.SaveChangesAsync(ct);
            return Finish();
        }
        // An address without an account is not stored: people type passwords into the wrong field.
        audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, known?.Email ?? "unknown", result.IsLockedOut ? "locked" : "rejected",
            NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
        await db.SaveChangesAsync(ct);
        ModelState.AddModelError(string.Empty, ui.T("account.sign-in-rejected"));
        return Page();
    }

    private IActionResult Finish() => Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage("/Admin/Index");
}
