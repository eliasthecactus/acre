using System.Security.Claims;
using Acre.Audit;
using Acre.Data;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

public sealed class LogoutModel(AcreDb db, SignInManager<IdentityUser> signIn, AuditLog audit) : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) is { } id)
        {
            audit.Record(id, "admin.sign-out", User.Identity?.Name ?? id, clientIp: NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
            await db.SaveChangesAsync(ct);
        }
        await signIn.SignOutAsync();
        return RedirectToPage("/Index");
    }
}
