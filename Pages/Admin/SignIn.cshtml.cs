using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>Single sign-on: the providers people may sign in with, and which groups give which role.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class SignInModel(AcreDb db, SsoSettings sso, IServiceProvider services) : AdminPage
{
    public IReadOnlyList<SsoProviderRow> Rows { get; private set; } = [];
    public string RedirectUri { get; private set; } = "";
    public string Self => Actor;

    /// <summary>The kind of provider being added.</summary>
    [BindProperty(SupportsGet = true)] public SignInKind? Add { get; set; }
    /// <summary>What was entered for a new provider that could not be saved.</summary>
    public ProviderInput? Draft { get; private set; }

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public Task<IActionResult> OnPostProviderAsync(string? key, SignInKind kind, string? name, string? authority, string? clientId, string? secret,
        string? groupsClaim, string? userBase, string? groupBase, CancellationToken ct)
    {
        var input = new ProviderInput(kind, name, authority, clientId, secret, groupsClaim, userBase, groupBase);
        if (string.IsNullOrEmpty(key))
            (Add, Draft) = (kind, input with { Secret = null });
        return ChangeAsync(async () =>
        {
            var saved = await sso.SaveProviderAsync(key, input, Actor, ct);
            try
            {
                if (LdapSignIn.Handles(saved.Kind))
                    await services.GetRequiredService<LdapSignIn>().TestAsync(saved, ct);
                else
                    await services.GetRequiredService<OpenIdSignIn>().TestAsync(saved, ct);
                Tell("notice.sso-provider-saved", saved.Name);
            }
            catch (DirectoryFailure failure)
            {
                Warn("notice.sso-provider-unreachable", saved.Name, Msg.TryDecode(failure.Message, out var problem) ? problem : failure.Message);
            }
        }, ct);
    }

    public Task<IActionResult> OnPostRemoveProviderAsync(string? key, CancellationToken ct) => ChangeAsync(async () =>
        Tell("notice.sso-provider-removed", await sso.RemoveProviderAsync(key, Actor, ct)), ct);

    public Task<IActionResult> OnPostSaveAsync(string? key, bool enabled, bool twoFactor, string? domains, CancellationToken ct) => ChangeAsync(async () =>
        Tell(await sso.SaveAsync(key, enabled, twoFactor, domains, Actor, ct) ? "notice.sso-saved" : "notice.no-changes"), ct);

    public Task<IActionResult> OnPostGroupAsync(string? key, string? group, ConsoleRole role, CancellationToken ct) => ChangeAsync(async () =>
        Tell($"notice.sso-group.{role}", await sso.SetGroupAsync(key, group, role, Actor, ct)), ct);

    public Task<IActionResult> OnPostRemoveGroupAsync(long id, CancellationToken ct) => ChangeAsync(async () =>
        Tell("notice.sso-group-removed", await sso.RemoveGroupAsync(id, Actor, ct)), ct);

    public Task<IActionResult> OnPostResetFactorAsync(string id, CancellationToken ct) => ChangeAsync(async () =>
        Tell("notice.sso-factor-reset", await sso.ResetFactorAsync(id, Actor, ct)), ct);

    private async Task<IActionResult> ChangeAsync(Func<Task> change, CancellationToken ct)
    {
        try
        {
            await change();
            return RedirectToPage(new { Add = (SignInKind?)null });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
        catch (DirectoryFailure failure)
        {
            Error(new UserError("err.sso-directory", Msg.TryDecode(failure.Message, out var problem) ? problem : failure.Message));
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
