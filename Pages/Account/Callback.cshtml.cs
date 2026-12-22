using Acre.Administration;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.SingleSignOn;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>Where the provider sends the browser back to, with a code or an error.</summary>
public sealed class CallbackModel(IServiceProvider services, ConsoleSignIn signIn, EnrollmentTicket enrollment) : PageModel
{
    [TempData] public string? Problem { get; set; }

    public async Task<IActionResult> OnGetAsync(string? code, string? state, string? error, CancellationToken ct)
    {
        var sso = services.GetRequiredService<SsoService>();
        if (services.GetRequiredService<SignInTickets>().Take(HttpContext, state) is not { } ticket)
            // Also when the sign-in began under another host name than the public address, where the cookie does not count.
            return Back(null, new Msg("sso.expired", (await sso.RedirectUriAsync(ct))[..^SsoService.CallbackPath.Length]));
        if (string.IsNullOrEmpty(code) || !string.IsNullOrEmpty(error))
            return Back(ticket.ReturnUrl, new Msg(error == "access_denied" ? "sso.cancelled" : "sso.failed"));
        IdentityUser user;
        SsoGrant grant;
        try
        {
            (user, grant) = await sso.CompleteAsync(ticket, code, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
        }
        catch (UserError failure)
        {
            return Back(ticket.ReturnUrl, failure.Text);
        }
        // A session of someone else in this browser must not survive.
        await signIn.SignOutAsync();
        if (grant.TwoFactor && await signIn.AskSecondFactorAsync(user))
            return RedirectToPage("./Verify", new { ticket.ReturnUrl });
        await signIn.SignInAsync(user, isPersistent: false);
        // The session opens nothing before the authenticator was added.
        if (grant.TwoFactor)
            return RedirectToPage("./Enroll", new { ticket = enrollment.Issue(user.Id) });
        return Url.IsLocalUrl(ticket.ReturnUrl) ? LocalRedirect(ticket.ReturnUrl!) : RedirectToPage("/Admin/Index");
    }

    private RedirectToPageResult Back(string? returnUrl, Msg problem)
    {
        Problem = problem.Encode();
        return RedirectToPage("./Login", new { returnUrl });
    }
}
