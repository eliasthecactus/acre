using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.SingleSignOn;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>
/// The sign-in. While single sign-on is on, it asks for the address first: a local account gets Acre's own password step and
/// never leaves Acre, everyone else goes to their provider or enters the password of their directory. Without single sign-on it asks for address and password at once.
/// </summary>
public sealed class LoginModel : PageModel
{
    private readonly AcreDb db;
    private readonly ConsoleSignIn signIn;
    private readonly EnrollmentTicket enrollment;
    private readonly AuditLog audit;
    private readonly SiteDefaults defaults;
    private readonly SsoService sso;
    private readonly SignInTickets tickets;
    private readonly Ui ui;

    // Not a primary constructor: the services of single sign-on are internal.
    public LoginModel(IServiceProvider services)
    {
        db = services.GetRequiredService<AcreDb>();
        signIn = services.GetRequiredService<ConsoleSignIn>();
        enrollment = services.GetRequiredService<EnrollmentTicket>();
        audit = services.GetRequiredService<AuditLog>();
        defaults = services.GetRequiredService<SiteDefaults>();
        sso = services.GetRequiredService<SsoService>();
        tickets = services.GetRequiredService<SignInTickets>();
        ui = services.GetRequiredService<Ui>();
    }

    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    /// <summary>The directory whose password is being entered.</summary>
    [BindProperty(SupportsGet = true)] public long? Provider { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(254, ErrorMessage = "val.length"), Display(Name = "field.email")] public string Email { get; set; } = "";
    [BindProperty, StringLength(256, ErrorMessage = "val.length"), Display(Name = "field.password")] public string? Password { get; set; }

    /// <summary>The providers to offer; empty while single sign-on is off.</summary>
    public IReadOnlyList<SignInOption> Options { get; private set; } = [];
    public bool AskPassword { get; private set; }
    public SignInOption? Directory { get; private set; }
    public bool AcceptsNames => Options.Any(o => o.AsksPassword);
    /// <summary>The provider's address to continue at. A page in between, because browsers do not let a form lead to another site.</summary>
    public string? ContinueUrl { get; private set; }
    public string? ContinueName { get; private set; }

    /// <summary>What went wrong at the provider, as an encoded message from the callback.</summary>
    [TempData] public string? Problem { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!defaults.Configured)
            return RedirectToPage("/Setup");
        // A session that lacks a second factor it now needs must be able to start over here.
        if (User.MayEnter())
            return Finish();
        if (Problem is { } problem)
            ModelState.AddModelError(string.Empty, ui.Msg(problem));
        await LoadAsync(ct);
        Directory = Options.FirstOrDefault(o => o.Id == Provider && o.AsksPassword);
        return Page();
    }

    /// <summary>The first step: only the address.</summary>
    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (!ModelState.IsValid || AskPassword)
            return Page();
        Email = Email.Trim();
        if (await sso.IsLocalAsync(Email))
        {
            AskPassword = true;
            return Page();
        }
        var domain = Email[(Email.LastIndexOf('@') + 1)..];
        // Only a directory knows names that are not addresses.
        var fitting = !Email.Contains('@') && AcceptsNames ? Options.Where(o => o.AsksPassword).ToArray() : Options;
        var option = fitting.Count == 1 ? fitting[0] : fitting.FirstOrDefault(o => o.Covers(domain));
        if (option is null)
        {
            ModelState.AddModelError(string.Empty, ui.T("login.choose"));
            return Page();
        }
        if (option.AsksPassword)
        {
            Directory = option;
            return Page();
        }
        var ticket = SignInTicket.Create(option.Id, ReturnUrl);
        try { ContinueUrl = await sso.StartAsync(ticket, Input.IsMailbox(Email) ? Email : null, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct); }
        catch (UserError error)
        {
            ModelState.AddModelError(string.Empty, ui.Msg(error.Text.Encode()));
            return Page();
        }
        ContinueName = option.Name;
        tickets.Store(HttpContext, ticket);
        return Page();
    }

    public async Task<IActionResult> OnPostPasswordAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        AskPassword = true;
        if (string.IsNullOrEmpty(Password))
            ModelState.AddModelError(nameof(Password), ui.T("val.required", ui.T("field.password")));
        if (!ModelState.IsValid) return Page();
        var result = await signIn.PasswordSignInAsync(Email, Password!, isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
            return RedirectToPage("./Verify", new { ReturnUrl });
        var known = await signIn.UserManager.FindByEmailAsync(Email);
        if (result.Succeeded)
        {
            audit.Record(known!.Id, AdministratorService.SignIn, known.Email ?? known.Id, clientIp: NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
            await db.SaveChangesAsync(ct);
            return Finish();
        }
        // An address without an account is not stored: people type passwords into the wrong field.
        audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, known?.Email ?? "unknown", result.IsLockedOut ? "locked" : "rejected",
            NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
        await db.SaveChangesAsync(ct);
        ModelState.AddModelError(string.Empty, ui.T("account.sign-in-rejected"));
        return Page();
    }

    /// <summary>The password of a directory.</summary>
    public async Task<IActionResult> OnPostDirectoryAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        Directory = Options.FirstOrDefault(o => o.Id == Provider && o.AsksPassword);
        if (Directory is null)
        {
            ModelState.AddModelError(string.Empty, ui.T("sso.unavailable"));
            return Page();
        }
        if (string.IsNullOrEmpty(Password))
            ModelState.AddModelError(nameof(Password), ui.T("val.required", ui.T("field.password")));
        if (!ModelState.IsValid) return Page();
        Email = Email.Trim();
        if (await sso.IsLocalAsync(Email))
        {
            // The password just entered may be the local one, which no directory may see.
            (Directory, AskPassword) = (null, true);
            ModelState.AddModelError(string.Empty, ui.T("login.local"));
            return Page();
        }
        try
        {
            var (user, grant) = await sso.SignInAsync(Directory.Id, Email, Password!, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            return await this.LandAsync(signIn, enrollment, user, grant, ReturnUrl);
        }
        catch (UserError error)
        {
            ModelState.AddModelError(string.Empty, ui.Msg(error.Text.Encode()));
            return Page();
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Options = await sso.OptionsAsync(ct);
        AskPassword = Options.Count == 0;
    }

    private IActionResult Finish() => Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage("/Admin/Index");
}
