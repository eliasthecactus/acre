using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Audit;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages;

public sealed class SetupModel(AcreDb db, RoleManager<IdentityRole> roles, UserManager<IdentityUser> users,
    SignInManager<IdentityUser> signIn, AuditLog audit, SiteDefaults defaults, Ui ui, TimeProvider time, CertificateService certificates, EnrollmentTicket tickets) : PageModel
{
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(80, ErrorMessage = "val.length"), Display(Name = "field.brand-name")] public string Name { get; set; } = Brand.DefaultName;
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(254, ErrorMessage = "val.length"), Display(Name = "field.email")] public string Email { get; set; } = "";
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(128, MinimumLength = 14, ErrorMessage = "val.length-range"), Display(Name = "field.password")] public string Password { get; set; } = "";
    [BindProperty, StringLength(254, ErrorMessage = "val.length"), Display(Name = "field.fallback-email")] public string? FallbackEmail { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.base-url")] public string BaseUrl { get; set; } = "";
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.time-zone")] public string TimeZone { get; set; } = "UTC";
    [BindProperty] public string Language { get; set; } = "";

    /// <summary>Setup is open to the first visitor until the first administrator exists; then it is closed for good.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Settings.AnyAsync(ct))
            return RedirectToPage("/Account/Login");
        Language = ui.Language;
        BaseUrl = $"https://{Request.Host.Value}";
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await db.Settings.AnyAsync(ct))
            return RedirectToPage("/Account/Login");
        if (!ModelState.IsValid)
            return Page();

        Email = Email.Trim();
        var name = Name.Trim();
        var fallback = string.IsNullOrWhiteSpace(FallbackEmail) ? Email : FallbackEmail.Trim();
        if (name.Length == 0) ModelState.AddModelError(nameof(Name), ui.T("err.brand-name"));
        if (!Input.IsMailbox(Email)) ModelState.AddModelError(nameof(Email), ui.T("err.mailbox"));
        if (!Input.IsMailbox(fallback)) ModelState.AddModelError(nameof(FallbackEmail), ui.T("err.fallback-mailbox"));
        var baseUrl = Input.CanonicalHttpsUrl(BaseUrl);
        if (baseUrl is null) ModelState.AddModelError(nameof(BaseUrl), ui.T("err.base-url"));
        var language = Cultures.Normalize(Language);
        if (language is null) ModelState.AddModelError(nameof(Language), ui.T("err.language"));
        var schedule = ScheduleRule.CreateDefault(DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime), TimeZone);
        if (Schedule.Validate(schedule) is { } error) ModelState.AddModelError(nameof(TimeZone), ui.Msg(error));
        if (!ModelState.IsValid) return Page();
        var localDate = TimeZoneInfo.ConvertTime(time.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(TimeZone));
        schedule = schedule with { Start = DateOnly.FromDateTime(localDate.DateTime) };

        await using var tx = await db.WriteAsync(ct);
        if (await db.Settings.AnyAsync(ct))
            return RedirectToPage("/Account/Login");
        var user = new IdentityUser { UserName = Email, Email = Email };
        if (!Accept(await users.CreateAsync(user, Password)) ||
            !Accept(await roles.CreateAsync(new IdentityRole(nameof(ConsoleRole.Admin)))) ||
            !Accept(await users.AddToRoleAsync(user, nameof(ConsoleRole.Admin))))
            return Page();
        db.Settings.Add(new Settings
        {
            FallbackEmail = fallback, BaseUrl = baseUrl!, ScheduleJson = ScheduleRule.Write(schedule), Language = language!,
            BrandName = name
        });
        audit.Record(user.Id, "setup.complete", "acre");
        audit.Record(user.Id, AdministratorService.SignIn, Email, clientIp: NetworkList.Text(HttpContext.Connection.RemoteIpAddress));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        defaults.Invalidate();
        // The public address is known now: replace the setup certificate with one from Acre's own authority.
        await certificates.MaintainAsync(ct);
        await signIn.SignInAsync(user, isPersistent: false);
        return RedirectToPage("/Account/Enroll", new { ticket = tickets.Issue(user.Id) });
    }

    private bool Accept(IdentityResult result)
    {
        foreach (var error in result.Errors)
            ModelState.AddModelError(string.Empty, error.Description);
        return result.Succeeded;
    }
}
