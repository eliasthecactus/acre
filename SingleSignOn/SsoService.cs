using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.SingleSignOn;

/// <summary>A provider as the sign-in page offers it.</summary>
public sealed record SignInOption(long Id, string Name, string? Domains)
{
    public bool Covers(string domain) => (Domains ?? "").Split(',').Contains(domain, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Signs people in through a provider and keeps asking whether they still may.</summary>
internal sealed class SsoService(AcreDb db, UserManager<IdentityUser> users, EntraSignIn entra, AuditLog audit, TimeProvider time)
{
    public const string CallbackPath = "/Account/Callback";
    /// <summary>The actor of what the background worker does.</summary>
    private const string Worker = "worker";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The providers someone can use now: on, with an enabled source and at least one group.</summary>
    public Task<SignInOption[]> OptionsAsync(CancellationToken ct) =>
        (from provider in db.SignInProviders.AsNoTracking()
         where provider.Enabled && db.SignInGroups.Any(g => g.ProviderId == provider.Id)
         join source in db.Sources.AsNoTracking() on provider.SourceId equals source.Id
         where source.Enabled
         orderby source.Name
         select new SignInOption(provider.Id, source.Name, provider.Domains)).ToArrayAsync(ct);

    /// <summary>Whether this address belongs to a local account with access. Such a person never goes to a provider.</summary>
    public async Task<bool> IsLocalAsync(string email) =>
        await users.FindByEmailAsync(email) is { } user && (await users.GetRolesAsync(user)).Intersect(Enum.GetNames<ConsoleRole>()).Any();

    public Task<string> RedirectUriAsync(CancellationToken ct) => db.Settings.AsNoTracking().Select(s => s.BaseUrl + CallbackPath).SingleAsync(ct);

    /// <summary>Where to send the browser for this ticket; null when the provider cannot be used.</summary>
    public async Task<string?> StartAsync(SignInTicket ticket, string? hint, CancellationToken ct) =>
        await SourceAsync(ticket.ProviderId, ct) is { } source ? EntraSignIn.AuthorizeUrl(source, ticket, await RedirectUriAsync(ct), hint) : null;

    /// <summary>
    /// Completes a sign-in: exchanges the code, asks the provider about the account and its groups, and returns the account.
    /// Throws a <see cref="UserError"/> with what to tell the person when there is no access.
    /// </summary>
    public async Task<(IdentityUser User, SsoGrant Grant)> CompleteAsync(SignInTicket ticket, string code, string? clientIp, CancellationToken ct)
    {
        var source = await SourceAsync(ticket.ProviderId, ct) ?? throw new UserError("sso.unavailable");
        var asked = await GroupIdsAsync(ticket.ProviderId, ct);
        string subject;
        AccountAccess access;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(SignInTimeout);
            try
            {
                subject = await entra.RedeemAsync(source, ticket, code, await RedirectUriAsync(limit.Token), limit.Token);
                access = await entra.CheckAsync(source, subject, asked, limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new DirectoryFailure("graph.timeout"); }
        }
        catch (DirectoryFailure failure)
        {
            // The person gets a general answer; administrators find the cause in the activity.
            audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, source.Name, Outcome(failure), clientIp);
            await db.SaveChangesAsync(ct);
            throw new UserError("sso.failed");
        }

        await using var tx = await db.WriteAsync(ct);
        var account = await db.SsoAccounts.SingleOrDefaultAsync(a => a.ProviderId == ticket.ProviderId && a.Subject == subject, ct);
        var role = access.Active ? SsoAccess.RoleOf(access.Groups, await GroupsAsync(ticket.ProviderId, ct)) : null;
        var label = $"{access.Address ?? access.Name ?? account?.Address ?? subject} ({source.Name})";
        if (role is null)
        {
            // Someone without access leaves no account behind, only the entry in the audit log.
            if (account is not null)
                await EndAsync(account);
            audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, label, access.Active ? "no-group" : "rejected", clientIp);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            throw new UserError("sso.no-access");
        }
        var now = time.GetUtcNow();
        if (account is null)
        {
            var created = new IdentityUser { UserName = SsoAccess.UserName(ticket.ProviderId, subject) };
            Ensure(await users.CreateAsync(created));
            db.SsoAccounts.Add(account = new SsoAccount { UserId = created.Id, ProviderId = ticket.ProviderId, Subject = subject, CreatedAt = now });
        }
        Apply(account, access, label, now);
        account.SignedInAt = now;
        var user = await users.FindByIdAsync(account.UserId) ?? throw new InvalidOperationException("The user of an SSO account is missing.");
        await db.SaveChangesAsync(ct);
        var grant = await SsoAccess.GrantAsync(db, user.Id, now, ct);
        if (grant?.Role is null)
            throw new UserError("sso.unavailable");
        if (await users.IsLockedOutAsync(user))
        {
            audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, label, "locked", clientIp);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            throw new UserError("err.account-locked");
        }
        // With a code still to come, the sign-in is recorded once that was entered.
        if (!grant.TwoFactor || !user.TwoFactorEnabled)
            audit.Record(user.Id, AdministratorService.SignIn, label, clientIp: clientIp);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (user, grant);
    }

    /// <summary>How an account is called in the audit log and on pages.</summary>
    public async Task<string> LabelAsync(IdentityUser user, CancellationToken ct = default) =>
        user.Email ?? await db.SsoAccounts.AsNoTracking().Where(a => a.UserId == user.Id).Select(a => a.Label).SingleOrDefaultAsync(ct) ?? user.Id;

    /// <summary>Asks the providers again about everyone who may still have a session.</summary>
    public async Task RecheckAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var session = now - SsoAccess.Session;
        var due = await (from account in db.SsoAccounts.AsNoTracking()
                         where account.CheckDueAt <= now && account.SignedInAt > session && account.Groups.Length > 0
                         join provider in db.SignInProviders.AsNoTracking() on account.ProviderId equals provider.Id
                         where provider.Enabled
                         orderby account.CheckDueAt
                         select new { account.UserId, account.Subject, account.ProviderId }).ToArrayAsync(ct);
        foreach (var group in due.GroupBy(a => a.ProviderId))
        {
            if (await SourceAsync(group.Key, ct) is not { } source)
                continue;
            var asked = await GroupIdsAsync(group.Key, ct);
            foreach (var item in group)
            {
                AccountAccess? access = null;
                string? error = null;
                try { access = await entra.CheckAsync(source, item.Subject, asked, ct); }
                catch (DirectoryFailure failure) { error = failure.Message; }
                await RecordAsync(item.UserId, access, error, source.Name, ct);
            }
        }
    }

    private async Task RecordAsync(string userId, AccountAccess? access, string? error, string source, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = time.GetUtcNow();
        if (await db.SsoAccounts.SingleOrDefaultAsync(a => a.UserId == userId, ct) is not { } account)
            return;
        if (access is null)
        {
            // Access goes on until the last confirmation is too old; SsoAccess decides that on each request.
            account.CheckError = error;
            account.CheckDueAt = now + SsoAccess.Retry;
        }
        else
        {
            var groups = await GroupsAsync(account.ProviderId, ct);
            var before = SsoAccess.RoleOf(account.Groups, groups);
            var after = access.Active ? SsoAccess.RoleOf(access.Groups, groups) : null;
            if (after is null)
            {
                await EndAsync(account);
                audit.Record(Worker, "admin.sso.end", account.Label);
            }
            else
            {
                Apply(account, access, $"{access.Address ?? access.Name ?? account.Subject} ({source})", now);
                if (after != before)
                    audit.Record(Worker, "admin.role.change", $"{account.Label}: {after}");
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void Apply(SsoAccount account, AccountAccess access, string label, DateTimeOffset now)
    {
        account.Address = access.Address;
        account.Name = access.Name ?? access.Address ?? account.Subject;
        account.Label = label;
        account.Groups = access.Groups;
        account.CheckedAt = now;
        account.CheckDueAt = now + SsoAccess.Interval;
        account.CheckError = null;
    }

    /// <summary>Takes the access away and ends every session on its next request.</summary>
    private async Task EndAsync(SsoAccount account)
    {
        account.Groups = [];
        account.CheckError = null;
        if (await users.FindByIdAsync(account.UserId) is { } user)
            Ensure(await users.UpdateSecurityStampAsync(user));
    }

    private async Task<DirectorySource?> SourceAsync(long provider, CancellationToken ct) =>
        await (from item in db.SignInProviders.AsNoTracking()
               where item.Id == provider && item.Enabled
               join source in db.Sources.AsNoTracking() on item.SourceId equals source.Id
               where source.Enabled && source.Kind == DirectoryKind.Entra
               select source).SingleOrDefaultAsync(ct);

    private Task<SignInGroup[]> GroupsAsync(long provider, CancellationToken ct) => db.SignInGroups.AsNoTracking().Where(g => g.ProviderId == provider).ToArrayAsync(ct);
    private Task<string[]> GroupIdsAsync(long provider, CancellationToken ct) => db.SignInGroups.AsNoTracking().Where(g => g.ProviderId == provider).Select(g => g.ExternalId).ToArrayAsync(ct);

    private static string Outcome(DirectoryFailure failure) => Msg.TryDecode(failure.Message, out var message) ? message!.Key : "failed";

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not update the account ({string.Join(", ", result.Errors.Select(e => e.Code))}).");
    }
}
