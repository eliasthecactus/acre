using Acre.Administration;
using Acre.Data;
using Acre.Infrastructure;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>Single sign-on: the directory sources people may sign in with, and which groups give which role.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class SignInModel(AcreDb db, SsoSettings sso) : AdminPage
{
    public IReadOnlyList<SsoSourceRow> Rows { get; private set; } = [];
    public string RedirectUri { get; private set; } = "";
    public string Self => Actor;

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public Task<IActionResult> OnPostSaveAsync(long source, bool enabled, bool twoFactor, string? domains, CancellationToken ct) => ChangeAsync(async () =>
        Tell(await sso.SaveAsync(source, enabled, twoFactor, domains, Actor, ct) ? "notice.sso-saved" : "notice.no-changes"), ct);

    public Task<IActionResult> OnPostGroupAsync(long source, long group, ConsoleRole role, CancellationToken ct) => ChangeAsync(async () =>
        Tell($"notice.sso-group.{role}", await sso.SetGroupAsync(source, group, role, Actor, ct)), ct);

    public Task<IActionResult> OnPostRemoveGroupAsync(long id, CancellationToken ct) => ChangeAsync(async () =>
        Tell("notice.sso-group-removed", await sso.RemoveGroupAsync(id, Actor, ct)), ct);

    public Task<IActionResult> OnPostResetFactorAsync(string id, CancellationToken ct) => ChangeAsync(async () =>
        Tell("notice.sso-factor-reset", await sso.ResetFactorAsync(id, Actor, ct)), ct);

    private async Task<IActionResult> ChangeAsync(Func<Task> change, CancellationToken ct)
    {
        try
        {
            await change();
            return RedirectToPage();
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        Rows = await sso.ListAsync(ct);
        RedirectUri = await db.Settings.AsNoTracking().Select(s => s.BaseUrl).SingleAsync(ct) + SsoService.CallbackPath;
        return Page();
    }
}
