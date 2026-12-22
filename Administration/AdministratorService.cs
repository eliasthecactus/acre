using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.Administration;

/// <summary>A console account as the settings list shows it.</summary>
public sealed record AdministratorRow(string Id, string Email, ConsoleRole Role, bool HasPassword, bool TwoFactor, DateTimeOffset? LockedUntil, DateTimeOffset? LastSignIn);

/// <summary>A one-time link with which an administrator chooses a password. Shown once; only its token is ever needed.</summary>
public sealed record AdministratorInvitation(string UserId, string Email, string Token);

/// <summary>
/// Local console accounts, administrators and maintainers: inviting, resetting and removing them and changing their role.
/// Nobody sets a password for someone else: a new or reset account gets a one-time link, valid for a day.
/// </summary>
public sealed class AdministratorService(AcreDb db, UserManager<IdentityUser> users, RoleManager<IdentityRole> roles, AuditLog audit, TimeProvider time)
{
    private static readonly string[] RoleNames = Enum.GetNames<ConsoleRole>();
    public const string SignIn = "admin.sign-in";

    public async Task<IReadOnlyList<AdministratorRow>> ListAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rows = await (from user in db.Users.AsNoTracking()
                          where db.UserRoles.Any(m => m.UserId == user.Id && db.Roles.Any(r => r.Id == m.RoleId && RoleNames.Contains(r.Name)))
                          orderby user.Email
                          select new
                          {
                              user.Id, user.Email, HasPassword = user.PasswordHash != null, user.TwoFactorEnabled, user.LockoutEnd,
                              Admin = db.UserRoles.Any(m => m.UserId == user.Id && db.Roles.Any(r => r.Id == m.RoleId && r.Name == nameof(ConsoleRole.Admin))),
                              LastSignIn = db.Audit.Where(a => a.Actor == user.Id && a.Action == SignIn).Max(a => (DateTimeOffset?)a.At)
                          }).ToArrayAsync(ct);
        return rows.Select(r => new AdministratorRow(r.Id, r.Email ?? r.Id, r.Admin ? ConsoleRole.Admin : ConsoleRole.Maintainer, r.HasPassword, r.TwoFactorEnabled,
            r.LockoutEnd > now ? r.LockoutEnd : null, r.LastSignIn)).ToArray();
    }

    public async Task<AdministratorInvitation> InviteAsync(string? email, ConsoleRole role, string actor, CancellationToken ct)
    {
        email = email?.Trim();
        if (!Input.IsMailbox(email))
            throw new UserError("err.mailbox");
        Known(role);
        await using var tx = await db.WriteAsync(ct);
        await RequireAdministratorAsync(actor);
        // A removed person keeps the account so the audit log still names them; inviting them again reuses it.
        var user = await users.FindByEmailAsync(email!);
        if (user is null)
            Ensure(await users.CreateAsync(user = new IdentityUser { UserName = email, Email = email }));
        else if (await HasAccessAsync(user))
            throw new UserError("err.admin-exists");
        await SetRoleAsync(user, role);
        var invitation = await IssueAsync(user);
        audit.Record(actor, "admin.invite", $"{invitation.Email}: {role}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return invitation;
    }

    /// <summary>Changes another person's role. Their open sessions have the new role from the next request on.</summary>
    public async Task<string?> ChangeRoleAsync(string id, ConsoleRole role, string actor, CancellationToken ct)
    {
        Known(role);
        await using var tx = await db.WriteAsync(ct);
        var user = await OtherAsync(id, actor);
        if (await users.IsInRoleAsync(user, role.ToString()))
            return null;
        await SetRoleAsync(user, role);
        if (role != ConsoleRole.Admin)
            await RequireLocalAdministratorAsync(actor, ct);
        var email = user.Email ?? user.Id;
        audit.Record(actor, "admin.role.change", $"{email}: {role}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return email;
    }

    /// <summary>Erases another person's password and authenticator, ends their sessions and returns a new link.</summary>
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
        var administrator = await users.IsInRoleAsync(user, nameof(ConsoleRole.Admin));
        await SetRoleAsync(user, null);
        if (administrator)
            await RequireLocalAdministratorAsync(actor, ct);
        await EraseAsync(user);
        var email = user.Email ?? user.Id;
        audit.Record(actor, "admin.remove", email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return email;
    }

    /// <summary>The invited person behind a link, or null when it expired, was used or was replaced.</summary>
    public async Task<IdentityUser?> InvitedAsync(string? id, string? token)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(token) || await users.FindByIdAsync(id) is not { } user ||
            !await HasAccessAsync(user))
            return null;
        return await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider,
            UserManager<IdentityUser>.ResetPasswordTokenPurpose, token) ? user : null;
    }

    /// <summary>
    /// Sets the password an invited person chose, which also signs them in; the link stops working with it. The account is null when the link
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
        audit.Record(invited.Id, SignIn, invited.Email ?? invited.Id, clientIp: clientIp);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (invited, result);
    }

    private async Task<IdentityUser> OtherAsync(string id, string actor)
    {
        await RequireAdministratorAsync(actor);
        if (id == actor)
            throw new UserError("err.admin-self");
        return await users.FindByIdAsync(id) is { } user && await HasAccessAsync(user) ? user : throw new UserError("err.admin-missing");
    }

    // Two administrators removing each other at the same moment must not leave none: the second one is no longer allowed to.
    private async Task RequireAdministratorAsync(string actor)
    {
        if (await users.FindByIdAsync(actor) is not { } user || !await users.IsInRoleAsync(user, nameof(ConsoleRole.Admin)) &&
            (await SsoAccess.GrantAsync(db, actor, time.GetUtcNow()))?.Role != ConsoleRole.Admin)
            throw new UserError("err.admin-missing");
    }

    // Someone signed in through a provider could otherwise remove the last account that works without it. A local
    // administrator doing this is one that remains.
    private async Task RequireLocalAdministratorAsync(string actor, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        if (!await db.Users.AnyAsync(u => (u.PasswordHash != null || u.Id == actor) &&
                db.UserRoles.Any(m => m.UserId == u.Id && db.Roles.Any(r => r.Id == m.RoleId && r.Name == nameof(ConsoleRole.Admin))), ct))
            throw new UserError("err.admin-last");
    }

    private static void Known(ConsoleRole role)
    {
        if (!Enum.IsDefined(role))
            throw new UserError("err.role");
    }

    private async Task<bool> HasAccessAsync(IdentityUser user) => (await users.GetRolesAsync(user)).Intersect(RoleNames).Any();

    private async Task SetRoleAsync(IdentityUser user, ConsoleRole? role)
    {
        foreach (var other in (await users.GetRolesAsync(user)).Intersect(RoleNames).Where(n => n != role?.ToString()).ToArray())
            Ensure(await users.RemoveFromRoleAsync(user, other));
        if (role?.ToString() is not { } name || await users.IsInRoleAsync(user, name))
            return;
        // Deployments from before there were roles only have the administrator role.
        if (!await roles.RoleExistsAsync(name))
            Ensure(await roles.CreateAsync(new IdentityRole(name)));
        Ensure(await users.AddToRoleAsync(user, name));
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
        await RemoveTwoFactorAsync(user);
        Ensure(await users.ResetAccessFailedCountAsync(user));
        Ensure(await users.SetLockoutEndDateAsync(user, null));
        // Ends every session on its next request and invalidates links issued before.
        Ensure(await users.UpdateSecurityStampAsync(user));
    }

    /// <summary>Removes the authenticator and a lockout from failed codes, and ends the sessions.</summary>
    internal async Task ClearFactorAsync(IdentityUser user)
    {
        await RemoveTwoFactorAsync(user);
        Ensure(await users.ResetAccessFailedCountAsync(user));
        Ensure(await users.SetLockoutEndDateAsync(user, null));
        Ensure(await users.UpdateSecurityStampAsync(user));
    }

    /// <summary>Turns two-factor sign-in off and deletes the authenticator key and all recovery codes. Ends the account's sessions.</summary>
    public async Task RemoveTwoFactorAsync(IdentityUser user)
    {
        Ensure(await users.SetTwoFactorEnabledAsync(user, false));
        Ensure(await users.ResetAuthenticatorKeyAsync(user));
        if (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null)
            throw new InvalidOperationException("Recovery codes were not removed.");
    }

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not update the account ({string.Join(", ", result.Errors.Select(e => e.Code))}).");
    }
}
