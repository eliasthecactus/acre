using Acre.Administration;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>The people who can sign in to the console: inviting, resetting and removing them, and their role.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class AdministratorsModel(AcreDb db, AdministratorService administrators) : AdminPage
{
    public IReadOnlyList<AdministratorRow> Rows { get; private set; } = [];
    public string Self => Actor;

    /// <summary>The link just issued. It is part of this one response only and stored nowhere.</summary>
    public string? InvitationUrl { get; private set; }
    public string? InvitationEmail { get; private set; }
    public string? Email { get; private set; }
    public ConsoleRole Role { get; private set; } = ConsoleRole.Maintainer;

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public Task<IActionResult> OnPostInviteAsync(string? email, ConsoleRole role, CancellationToken ct)
    {
        Role = role;
        Email = email;
        return IssueAsync(() => administrators.InviteAsync(email, role, Actor, ct), ct);
    }

    public Task<IActionResult> OnPostResetAsync(string id, CancellationToken ct) =>
        IssueAsync(() => administrators.ResetAsync(id, Actor, ct), ct);

    public Task<IActionResult> OnPostRoleAsync(string id, ConsoleRole role, CancellationToken ct) => ChangeAsync(async () =>
    {
        if (await administrators.ChangeRoleAsync(id, role, Actor, ct) is { } email)
            Tell("notice.role-changed", email);
        else
            Tell("notice.no-changes");
    }, ct);

    public Task<IActionResult> OnPostRemoveAsync(string id, CancellationToken ct) =>
        ChangeAsync(async () => Tell("notice.admin-removed", await administrators.RemoveAsync(id, Actor, ct)), ct);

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

    private async Task<IActionResult> IssueAsync(Func<Task<AdministratorInvitation>> issue, CancellationToken ct)
    {
        try
        {
            var invitation = await issue();
            var baseUrl = await db.Settings.AsNoTracking().Select(s => s.BaseUrl).SingleAsync(ct);
            InvitationUrl = baseUrl + Url.Page("/Account/Invitation", new { id = invitation.UserId, token = invitation.Token });
            InvitationEmail = invitation.Email;
            Email = null;
        }
        catch (UserError error)
        {
            Error(error);
        }
        return await ShowAsync(ct);
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        Rows = await administrators.ListAsync(ct);
        return Page();
    }
}
