using System.ComponentModel.DataAnnotations;
using Acre.Localization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

public sealed class VerifyModel(SignInManager<IdentityUser> signIn, Ui ui) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty] public bool Recovery { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(32, ErrorMessage = "val.length"), Display(Name = "field.code")] public string Code { get; set; } = "";

    public async Task<IActionResult> OnGetAsync() => await signIn.GetTwoFactorAuthenticationUserAsync() is null
        ? RedirectToPage("./Login", new { ReturnUrl }) : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (await signIn.GetTwoFactorAuthenticationUserAsync() is null)
            return RedirectToPage("./Login", new { ReturnUrl });
        if (!ModelState.IsValid) return Page();
        var result = Recovery
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(Code.Trim())
            : await signIn.TwoFactorAuthenticatorSignInAsync(EnrollModel.Normalize(Code), isPersistent: false, rememberClient: false);
        if (result.Succeeded)
            return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage("/Admin/Index");
        ModelState.AddModelError(string.Empty, ui.T("account.verify-rejected"));
        return Page();
    }
}
