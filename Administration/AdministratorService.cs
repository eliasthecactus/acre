using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.Administration;

/// <summary>An administrator account as the settings list shows it.</summary>
public sealed record AdministratorRow(string Id, string Email, bool HasPassword, bool TwoFactor, DateTimeOffset? LockedUntil, DateTimeOffset? LastSignIn);

/// <summary>A one-time link with which an administrator chooses a password. Shown once; only its token is ever needed.</summary>
public sealed record AdministratorInvitation(string UserId, string Email, string Token);

/// <summary>
/// Local administrator accounts: inviting, resetting and removing them. Nobody sets a password for someone else: a new or
/// reset account gets a one-time link, valid for a day, and enrolls its own authenticator after choosing a password.
/// </summary>
public sealed class AdministratorService(AcreDb db, UserManager<IdentityUser> users, AuditLog audit, TimeProvider time)
{
    public const string Role = "Admin";
    public const string SignIn = "admin.sign-in";

    public async Task<IReadOnlyList<AdministratorRow>> ListAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rows = await (from user in db.Users.AsNoTracking()
                          where db.UserRoles.Any(m => m.UserId == user.Id && db.Roles.Any(r => r.Id == m.RoleId && r.Name == Role))
                          orderby user.Email
                          select new
                          {
                              user.Id, user.Email, HasPassword = user.PasswordHash != null, user.TwoFactorEnabled, user.LockoutEnd,
                              LastSignIn = db.Audit.Where(a => a.Actor == user.Id && a.Action == SignIn).Max(a => (DateTimeOffset?)a.At)
                          }).ToArrayAsync(ct);
        return rows.Select(r => new AdministratorRow(r.Id, r.Email ?? r.Id, r.HasPassword, r.TwoFactorEnabled,
            r.LockoutEnd > now ? r.LockoutEnd : null, r.LastSignIn)).ToArray();
    }

    public async Task<AdministratorInvitation> InviteAsync(string? email, string actor, CancellationToken ct)
    {
        email = email?.Trim();
        if (!Input.IsMailbox(email))
            throw new UserError("err.mailbox");
        await using var tx = await db.WriteAsync(ct);
        await RequireAdministratorAsync(actor);
        // A removed administrator keeps the account so the audit log still names them; inviting them again reuses it.
        var user = await users.FindByEmailAsync(email!);
        if (user is null)
            Ensure(await users.CreateAsync(user = new IdentityUser { UserName = email, Email = email }));
        else if (await users.IsInRoleAsync(user, Role))
            throw new UserError("err.admin-exists");
        Ensure(await users.AddToRoleAsync(user, Role));
        var invitation = await IssueAsync(user);
        audit.Record(actor, "admin.invite", invitation.Email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return invitation;
    }

    /// <summary>Erases another administrator's password and authenticator, ends their sessions and returns a new link.</summary>
    public async Task<AdministratorInvitation> ResetAsync(string id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var user = await OtherAsync(id, actor);
        var invitation = await IssueAsync(user);
        audit.Record(actor, "admin.reset", invitation.Email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return invitation;
    }

    public async Task<string> RemoveAsync(string id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var user = await OtherAsync(id, actor);
        Ensure(await users.RemoveFromRoleAsync(user, Role));
        await EraseAsync(user);
        var email = user.Email ?? user.Id;
        audit.Record(actor, "admin.remove", email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return email;
    }

    /// <summary>The invited administrator behind a link, or null when it expired, was used or was replaced.</summary>
    public async Task<IdentityUser?> InvitedAsync(string? id, string? token)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(token) || await users.FindByIdAsync(id) is not { } user ||
            !await users.IsInRoleAsync(user, Role))
            return null;
        return await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider,
            UserManager<IdentityUser>.ResetPasswordTokenPurpose, token) ? user : null;
    }

    /// <summary>
    /// Sets the password an invited administrator chose; the link stops working with it. The account is null when the link
    /// stopped working meanwhile or the password was refused.
    /// </summary>
    public async Task<(IdentityUser? Account, IdentityResult Result)> AcceptAsync(string? id, string? token, string password, string? clientIp, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        // Loaded with the lock held: taking it detaches everything read before.
        if (await InvitedAsync(id, token) is not { } invited)
            return (null, IdentityResult.Failed(users.ErrorDescriber.InvalidToken()));
        var result = await users.ResetPasswordAsync(invited, token!, password);
        if (!result.Succeeded)
            return (null, result);
        audit.Record(invited.Id, "admin.invitation.accept", invited.Email ?? invited.Id, clientIp: clientIp);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (invited, result);
    }

    private async Task<IdentityUser> OtherAsync(string id, string actor)
    {
        await RequireAdministratorAsync(actor);
        if (id == actor)
            throw new UserError("err.admin-self");
        return await users.FindByIdAsync(id) is { } user && await users.IsInRoleAsync(user, Role) ? user : throw new UserError("err.admin-missing");
    }

    // Two administrators removing each other at the same moment must not leave none: the second one is no longer allowed to.
    private async Task RequireAdministratorAsync(string actor)
    {
        if (await users.FindByIdAsync(actor) is not { } user || !await users.IsInRoleAsync(user, Role))
            throw new UserError("err.admin-missing");
    }

    private async Task<AdministratorInvitation> IssueAsync(IdentityUser user)
    {
        await EraseAsync(user);
        return new AdministratorInvitation(user.Id, user.Email!, await users.GeneratePasswordResetTokenAsync(user));
    }

    private async Task EraseAsync(IdentityUser user)
    {
        if (await users.HasPasswordAsync(user))
            Ensure(await users.RemovePasswordAsync(user));
        Ensure(await users.SetTwoFactorEnabledAsync(user, false));
        Ensure(await users.ResetAuthenticatorKeyAsync(user));
        if (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null)
            throw new InvalidOperationException("Recovery codes were not removed.");
        Ensure(await users.ResetAccessFailedCountAsync(user));
        Ensure(await users.SetLockoutEndDateAsync(user, null));
        // Ends every session on its next request and invalidates links issued before.
        Ensure(await users.UpdateSecurityStampAsync(user));
    }

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not update the administrator account ({string.Join(", ", result.Errors.Select(e => e.Code))}).");
    }
}
