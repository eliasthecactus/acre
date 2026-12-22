using System.ComponentModel.DataAnnotations;
using Acre.Audit;
using Acre.Data;
using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Acre.Pages.Admin;

/// <summary>The signed-in administrator's own password and recovery codes. Both changes ask for the current password.</summary>
public sealed class AccountModel(AcreDb db, UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn, AuditLog audit) : AdminPage
{
    public string Email { get; private set; } = "";
    public int CodesLeft { get; private set; }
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
        // The new security stamp ends every other session; this one continues with its two factors.
        await signIn.RefreshSignInAsync(user);
        Tell("notice.password-changed");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCodesAsync(CodesForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync();
        var user = await CurrentAsync();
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
        await users.GetUserAsync(User) ?? throw new InvalidOperationException("The signed-in administrator does not exist.");

    private async Task<IActionResult> ShowAsync()
    {
        var user = await CurrentAsync();
        Email = user.Email ?? user.Id;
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

    public sealed class CodesForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.password-current")]
        public string? CurrentPassword { get; set; }
    }
}
