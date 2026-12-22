using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Localization;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>An invited or reset person chooses a password with a one-time link, then may add an authenticator.</summary>
public sealed class InvitationModel(AdministratorService administrators, SignInManager<IdentityUser> signIn, EnrollmentTicket tickets, Ui ui) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Id { get; set; }
    [BindProperty(SupportsGet = true)] public string? Token { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(128, MinimumLength = 14, ErrorMessage = "val.length-range"), Display(Name = "field.password")] public string Password { get; set; } = "";
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-confirm")] public string Confirm { get; set; } = "";

    /// <summary>The account the link belongs to; null when the link no longer works.</summary>
    public string? Email { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Email = (await administrators.InvitedAsync(Id, Token))?.Email;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        Email = (await administrators.InvitedAsync(Id, Token))?.Email;
        if (Email is null)
            return Page();
        if (!ModelState.IsValid)
            return Page();
        if (Password != Confirm)
        {
            ModelState.AddModelError(string.Empty, ui.T("err.password-mismatch"));
            return Page();
        }
        var (user, result) = await administrators.AcceptAsync(Id, Token, Password, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
        if (user is null)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error.Description);
            return Page();
        }
        await signIn.SignInAsync(user, isPersistent: false);
        return RedirectToPage("./Enroll", new { ticket = tickets.Issue(user.Id) });
    }
}
