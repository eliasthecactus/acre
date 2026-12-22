using Acre.Infrastructure;
using Acre.SingleSignOn;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>The buttons of the sign-in page: sends the browser to the provider.</summary>
public sealed class SsoModel(IServiceProvider services) : PageModel
{
    [TempData] public string? Problem { get; set; }

    public async Task<IActionResult> OnGetAsync(long id, string? returnUrl, CancellationToken ct)
    {
        var ticket = SignInTicket.Create(id, returnUrl);
        try
        {
            var target = await services.GetRequiredService<SsoService>().StartAsync(ticket, null, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            services.GetRequiredService<SignInTickets>().Store(HttpContext, ticket);
            return Redirect(target);
        }
        catch (UserError error)
        {
            Problem = error.Text.Encode();
            return RedirectToPage("./Login", new { returnUrl });
        }
    }
}
