using Acre.SingleSignOn;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>The buttons of the sign-in page: sends the browser to the provider.</summary>
public sealed class SsoModel(IServiceProvider services) : PageModel
{
    public async Task<IActionResult> OnGetAsync(long id, string? returnUrl, CancellationToken ct)
    {
        var ticket = SignInTicket.Create(id, returnUrl);
        if (await services.GetRequiredService<SsoService>().StartAsync(ticket, null, ct) is not { } target)
            return RedirectToPage("./Login", new { returnUrl });
        services.GetRequiredService<SignInTickets>().Store(HttpContext, ticket);
        return Redirect(target);
    }
}
