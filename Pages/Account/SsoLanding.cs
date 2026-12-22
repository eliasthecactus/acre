using Acre.Administration;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>What follows once a provider or a directory has confirmed someone: the second factor if it is on, then the console.</summary>
internal static class SsoLanding
{
    public static async Task<IActionResult> LandAsync(this PageModel page, ConsoleSignIn signIn, EnrollmentTicket enrollment, IdentityUser user, SsoGrant grant, string? returnUrl)
    {
        // A session of someone else in this browser must not survive.
        await signIn.SignOutAsync();
        if (grant.TwoFactor && await signIn.AskSecondFactorAsync(user))
            return page.RedirectToPage("./Verify", new { ReturnUrl = returnUrl });
        await signIn.SignInAsync(user, isPersistent: false);
        // The session opens nothing before the authenticator was added.
        if (grant.TwoFactor)
            return page.RedirectToPage("./Enroll", new { ticket = enrollment.Issue(user.Id) });
        return page.Url.IsLocalUrl(returnUrl) ? page.LocalRedirect(returnUrl!) : page.RedirectToPage("/Admin/Index");
    }
}
