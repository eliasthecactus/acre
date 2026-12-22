using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Localization;
using Acre.SingleSignOn;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

public sealed class VerifyModel(AcreDb db, SignInManager<IdentityUser> signIn, AuditLog audit, Ui ui, IServiceProvider services) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty] public bool Recovery { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(32, ErrorMessage = "val.length"), Display(Name = "field.code")] public string Code { get; set; } = "";

    public async Task<IActionResult> OnGetAsync() => await signIn.GetTwoFactorAuthenticationUserAsync() is null
        ? RedirectToPage("./Login", new { ReturnUrl }) : Page();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await signIn.GetTwoFactorAuthenticationUserAsync() is not { } user)
            return RedirectToPage("./Login", new { ReturnUrl });
        if (!ModelState.IsValid) return Page();
        var result = Recovery
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(Code.Trim())
            : await signIn.TwoFactorAuthenticatorSignInAsync(EnrollModel.Normalize(Code), isPersistent: false, rememberClient: false);
        audit.Record(result.Succeeded ? user.Id : AuditLog.Anonymous, AdministratorService.SignIn, await services.GetRequiredService<SsoService>().LabelAsync(user, ct),
            result.Succeeded ? Recovery ? "recovery-code" : "ok" : result.IsLockedOut ? "locked" : "code-rejected",
            NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
        await db.SaveChangesAsync(ct);
        if (result.Succeeded)
            return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage("/Admin/Index");
        ModelState.AddModelError(string.Empty, ui.T("account.verify-rejected"));
        return Page();
    }
}
