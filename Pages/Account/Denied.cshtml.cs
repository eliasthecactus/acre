using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>Where someone lands who is signed in but may not open the page they asked for.</summary>
public sealed class DeniedModel : PageModel
{
    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated != true)
            return RedirectToPage("./Login");
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Page();
    }
}
