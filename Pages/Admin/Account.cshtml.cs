using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using Acre.Audit;
using Acre.Data;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Acre.Pages.Admin;

/// <summary>The signed-in person's own password, authenticator and recovery codes. Every change asks for the current password.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class AccountModel(AcreDb db, UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn, AuditLog audit,
    AdministratorService administrators, EnrollmentTicket tickets) : AdminPage
{
    public string Email { get; private set; } = "";
    public int CodesLeft { get; private set; }
    public bool TwoFactor { get; private set; }
    /// <summary>The provider someone signed in with. Their password is there, and the settings decide about the second factor.</summary>
    public string? Provider => User.Provider();
    /// <summary>New codes, shown in this one response only.</summary>
    public IReadOnlyList<string>? RecoveryCodes { get; private set; }

    public Task<IActionResult> OnGetAsync() => ShowAsync();

    public async Task<IActionResult> OnPostPasswordAsync(PasswordForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync();
        if (form.NewPassword != form.Confirm)
        {
            Error("err.password-mismatch");
            return await ShowAsync();
        }
        var user = await CurrentAsync();
        if (Provider is not null)
            return RedirectToPage();
        if (!await ConfirmAsync(user, form.CurrentPassword, "admin.password.change", ct))
            return await ShowAsync();
        await using (var tx = await db.WriteAsync(ct))
        {
            // Taking the lock detaches everything read before.
            user = await CurrentAsync();
            var result = await users.ChangePasswordAsync(user, form.CurrentPassword!, form.NewPassword!);
            if (!result.Succeeded)
            {
                foreach (var error in result.Errors)
                    ModelState.AddModelError(string.Empty, error.Description);
                return await ShowAsync();
            }
            Record(user, "admin.password.change", "ok");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        // The new security stamp ends every other session; this one continues, with its second factor if it had one.
        await signIn.RefreshSignInAsync(user);
        Tell("notice.password-changed");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCodesAsync(CodesForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync();
        var user = await CurrentAsync();
        if (Provider is not null)
            return RedirectToPage();
        if (!user.TwoFactorEnabled)
            return RedirectToPage();
        if (!await ConfirmAsync(user, form.CurrentPassword, "admin.recovery-codes.renew", ct))
            return await ShowAsync();
        await using (var tx = await db.WriteAsync(ct))
        {
            user = await CurrentAsync();
            RecoveryCodes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10)
                ?? throw new InvalidOperationException("Recovery codes were not stored.")).ToArray();
            Record(user, "admin.recovery-codes.renew", "ok");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return await ShowAsync();
    }

    /// <summary>Opens the page that adds an authenticator, after the password was confirmed.</summary>
    public async Task<IActionResult> OnPostEnrollAsync(CodesForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync();
        var user = await CurrentAsync();
        if (Provider is not null || user.TwoFactorEnabled)
            return RedirectToPage();
        if (!await ConfirmAsync(user, form.CurrentPassword, "admin.mfa.enroll", ct))
            return await ShowAsync();
        return RedirectToPage("/Account/Enroll", new { ticket = tickets.Issue(user.Id), returnUrl = Url.Page("/Admin/Account") });
    }

    /// <summary>Turns two-factor sign-in off. Needs the password and a current or recovery code.</summary>
    public async Task<IActionResult> OnPostRemoveFactorAsync(FactorForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync();
        var user = await CurrentAsync();
        if (Provider is not null)
            return RedirectToPage();
        if (!user.TwoFactorEnabled)
            return RedirectToPage();
        if (!await ConfirmAsync(user, form.CurrentPassword, "admin.mfa.remove", ct))
            return await ShowAsync();
        await using (var tx = await db.WriteAsync(ct))
        {
            user = await CurrentAsync();
            var accepted = await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, Acre.Pages.Account.EnrollModel.Normalize(form.Code!))
                || (await users.RedeemTwoFactorRecoveryCodeAsync(user, form.Code!.Trim())).Succeeded;
            if (accepted)
            {
                await administrators.RemoveTwoFactorAsync(user);
                await users.ResetAccessFailedCountAsync(user);
            }
            else
                await users.AccessFailedAsync(user);
            Record(user, "admin.mfa.remove", accepted ? "ok" : "code-rejected");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (!accepted)
            {
                Error("account.verify-rejected");
                return await ShowAsync();
            }
        }
        // Ends every other session; this one continues as a sign-in with the password alone.
        await signIn.SignInAsync(user, isPersistent: false);
        Tell("notice.mfa-removed");
        return RedirectToPage();
    }

    /// <summary>Checks the current password. Wrong ones count towards the lockout, so a borrowed session cannot guess it.</summary>
    private async Task<bool> ConfirmAsync(IdentityUser user, string? password, string action, CancellationToken ct)
    {
        var result = await signIn.CheckPasswordSignInAsync(user, password ?? "", lockoutOnFailure: true);
        if (result.Succeeded)
            return true;
        Record(user, action, result.IsLockedOut ? "locked" : "rejected");
        await db.SaveChangesAsync(ct);
        Error(result.IsLockedOut ? "err.account-locked" : "identity.password-mismatch");
        return false;
    }

    private void Record(IdentityUser user, string action, string outcome) =>
        audit.Record(user.Id, action, user.Email ?? user.Id, outcome, NetworkList.Text(HttpContext.Connection.RemoteIpAddress));

    private async Task<IdentityUser> CurrentAsync() =>
        await users.GetUserAsync(User) ?? throw new InvalidOperationException("The signed-in person does not exist.");

    private async Task<IActionResult> ShowAsync()
    {
        var user = await CurrentAsync();
        Email = User.Identity?.Name ?? user.Id;
        TwoFactor = user.TwoFactorEnabled;
        CodesLeft = await users.CountRecoveryCodesAsync(user);
        return Page();
    }

    public sealed class PasswordForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-current")]
        public string? CurrentPassword { get; set; }

        [Required(ErrorMessage = "val.required"), StringLength(128, MinimumLength = 14, ErrorMessage = "val.length-range"), Display(Name = "field.password-new")]
        public string? NewPassword { get; set; }

        [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-confirm")]
        public string? Confirm { get; set; }
    }

    public sealed class FactorForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-current")]
        public string? CurrentPassword { get; set; }

        [Required(ErrorMessage = "val.required"), StringLength(32, ErrorMessage = "val.length"), Display(Name = "field.code")]
        public string? Code { get; set; }
    }

    public sealed class CodesForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-current")]
        public string? CurrentPassword { get; set; }
    }
}
