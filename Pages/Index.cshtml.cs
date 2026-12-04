using Acre.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages;

public sealed class IndexModel(AcreDb db) : PageModel
{
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await db.Settings.AnyAsync(ct)) return RedirectToPage("/Setup");
        if (!User.IsInRole("Admin")) return RedirectToPage("/Account/Login");
        return RedirectToPage(User.HasClaim("amr", "mfa") ? "/Admin/Index" : "/Account/Enroll");
    }
}
