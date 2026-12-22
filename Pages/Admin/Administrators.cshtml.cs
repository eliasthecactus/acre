using Acre.Administration;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>The people who can sign in to the administration: inviting, resetting and removing them.</summary>
public sealed class AdministratorsModel(AcreDb db, AdministratorService administrators) : AdminPage
{
    public IReadOnlyList<AdministratorRow> Rows { get; private set; } = [];
    public string Self => Actor;

    /// <summary>The link just issued. It is part of this one response only and stored nowhere.</summary>
    public string? InvitationUrl { get; private set; }
    public string? InvitationEmail { get; private set; }
    public string? Email { get; private set; }

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public Task<IActionResult> OnPostInviteAsync(string? email, CancellationToken ct)
    {
        Email = email;
        return IssueAsync(() => administrators.InviteAsync(email, Actor, ct), ct);
    }

    public Task<IActionResult> OnPostResetAsync(string id, CancellationToken ct) =>
        IssueAsync(() => administrators.ResetAsync(id, Actor, ct), ct);

    public async Task<IActionResult> OnPostRemoveAsync(string id, CancellationToken ct)
    {
        try
        {
            Tell("notice.admin-removed", await administrators.RemoveAsync(id, Actor, ct));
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
