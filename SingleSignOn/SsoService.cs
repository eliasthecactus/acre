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
public sealed record SignInOption(long Id, SignInKind Kind, string Name, string? Domains)
{
    public bool Covers(string domain) => (Domains ?? "").Split(',').Contains(domain, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Signs people in through a provider and keeps asking whether they still may.</summary>
internal sealed class SsoService(AcreDb db, UserManager<IdentityUser> users, EntraSignIn entra, OpenIdSignIn openId, AuditLog audit, TimeProvider time)
{
    public const string CallbackPath = "/Account/Callback";
    /// <summary>The actor of what the background worker does.</summary>
    private const string Worker = "worker";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The providers someone can use now: on, with an enabled source and at least one group.</summary>
    public async Task<SignInOption[]> OptionsAsync(CancellationToken ct) =>
        (await Usable().Where(t => db.SignInGroups.Any(g => g.ProviderId == t.Provider.Id)).ToArrayAsync(ct))
            .Select(t => new SignInOption(t.Provider.Id, t.Provider.Kind, t.Name, t.Provider.Domains)).OrderBy(o => o.Name, StringComparer.CurrentCulture).ToArray();

    /// <summary>Whether this address belongs to a local account with access. Such a person never goes to a provider.</summary>
    public async Task<bool> IsLocalAsync(string email) =>
        await users.FindByEmailAsync(email) is { } user && (await users.GetRolesAsync(user)).Intersect(Enum.GetNames<ConsoleRole>()).Any();

    public Task<string> RedirectUriAsync(CancellationToken ct) => db.Settings.AsNoTracking().Select(s => s.BaseUrl + CallbackPath).SingleAsync(ct);

    /// <summary>Where to send the browser for this ticket. Throws a <see cref="UserError"/> when the provider cannot be used.</summary>
    public async Task<string> StartAsync(SignInTicket ticket, string? hint, string? clientIp, CancellationToken ct)
    {
        var target = await TargetAsync(ticket.ProviderId, ct) ?? throw new UserError("sso.unavailable");
        var redirect = await RedirectUriAsync(ct);
        return await AskAsync(target, clientIp, async limit => target.Source is { } source
            ? EntraSignIn.AuthorizeUrl(source, ticket, redirect, hint)
            : await openId.AuthorizeUrlAsync(target.Provider, ticket, redirect, hint, limit), ct);
    }

    /// <summary>
    /// Completes a sign-in: exchanges the code, asks the provider about the account and its groups, and returns the account.
    /// Throws a <see cref="UserError"/> with what to tell the person when there is no access.
    /// </summary>
    public async Task<(IdentityUser User, SsoGrant Grant)> CompleteAsync(SignInTicket ticket, string code, string? clientIp, CancellationToken ct)
    {
        var target = await TargetAsync(ticket.ProviderId, ct) ?? throw new UserError("sso.unavailable");
        var asked = await GroupIdsAsync(ticket.ProviderId, ct);
        var redirect = await RedirectUriAsync(ct);
        var (subject, access, refreshToken) = await AskAsync(target, clientIp, async limit =>
        {
            if (target.Source is not { } source)
                return await openId.RedeemAsync(target.Provider, ticket, code, redirect, asked, limit);
            var id = await entra.RedeemAsync(source, ticket, code, redirect, limit);
            return new OpenIdAnswer(id, await entra.CheckAsync(source, id, asked, limit), null);
        }, ct);

        await using var tx = await db.WriteAsync(ct);
        var account = await db.SsoAccounts.SingleOrDefaultAsync(a => a.ProviderId == ticket.ProviderId && a.Subject == subject, ct);
        var role = access.Active ? SsoAccess.RoleOf(access.Groups, await GroupsAsync(ticket.ProviderId, ct)) : null;
        var label = $"{access.Address ?? access.Name ?? account?.Address ?? subject} ({target.Name})";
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
        Apply(account, access, label, refreshToken, now);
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

    /// <summary>Talks to a provider for someone who is waiting. They get a general answer; administrators find the cause in the activity.</summary>
    private async Task<T> AskAsync<T>(SignInTarget target, string? clientIp, Func<CancellationToken, Task<T>> ask, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(SignInTimeout);
            try { return await ask(limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new DirectoryFailure(target.Source is null ? "app.timeout" : "graph.timeout"); }
        }
        catch (DirectoryFailure failure)
        {
            audit.Record(AuditLog.Anonymous, AdministratorService.SignIn, target.Name, Outcome(failure), clientIp);
            await db.SaveChangesAsync(ct);
            throw new UserError("sso.failed");
        }
    }

    /// <summary>How an account is called in the audit log and on pages.</summary>
    public async Task<string> LabelAsync(IdentityUser user, CancellationToken ct = default) =>
        user.Email ?? await db.SsoAccounts.AsNoTracking().Where(a => a.UserId == user.Id).Select(a => a.Label).SingleOrDefaultAsync(ct) ?? user.Id;

    /// <summary>Asks the providers again about everyone who may still have a session.</summary>
    public async Task RecheckAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var session = now - SsoAccess.Session;
        // Nobody can have a session any more, so there is nothing left to ask.
        await db.SsoAccounts.Where(a => a.RefreshToken != null && a.SignedInAt <= session).ExecuteUpdateAsync(s => s.SetProperty(a => a.RefreshToken, (string?)null), ct);
        var due = await (from account in db.SsoAccounts.AsNoTracking()
                         where account.CheckDueAt <= now && account.SignedInAt > session && account.Groups.Length > 0
                         join provider in db.SignInProviders.AsNoTracking() on account.ProviderId equals provider.Id
                         where provider.Enabled && (provider.SourceId != null || account.RefreshToken != null)
                         orderby account.CheckDueAt
                         select new { account.UserId, account.Subject, account.ProviderId, account.SignedInAt, account.RefreshToken }).ToArrayAsync(ct);
        foreach (var group in due.GroupBy(a => a.ProviderId))
        {
            if (await TargetAsync(group.Key, ct) is not { } target)
                continue;
            var asked = await GroupIdsAsync(group.Key, ct);
            string? down = null;
            foreach (var item in group)
            {
                OpenIdAnswer? answer = null;
                var error = down;
                if (down is null)
                    try
                    {
                        answer = target.Source is { } source
                            ? new OpenIdAnswer(item.Subject, await entra.CheckAsync(source, item.Subject, asked, ct), null)
                            : await openId.RenewAsync(target.Provider, item.Subject, item.RefreshToken!, asked, ct);
                    }
                    catch (DirectoryFailure failure)
                    {
                        error = failure.Message;
                        // Waiting for the same timeout with everyone else would hold up the other providers.
                        if (Outcome(failure) is "app.unreachable" or "app.timeout" or "graph.unreachable" or "graph.timeout")
                            down = error;
                    }
                await RecordAsync(item.UserId, item.SignedInAt, answer, error, target.Name, ct);
            }
        }
    }

    private async Task RecordAsync(string userId, DateTimeOffset signedInAt, OpenIdAnswer? answer, string? error, string source, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = time.GetUtcNow();
        // Whoever signed in again meanwhile has a newer answer than this one.
        if (await db.SsoAccounts.SingleOrDefaultAsync(a => a.UserId == userId, ct) is not { } account || account.SignedInAt != signedInAt)
            return;
        if (answer?.Access is not { } access)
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
                Apply(account, access, $"{access.Address ?? access.Name ?? account.Subject} ({source})", answer.RefreshToken, now);
                if (after != before)
                    audit.Record(Worker, "admin.role.change", $"{account.Label}: {after}");
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void Apply(SsoAccount account, AccountAccess access, string label, string? refreshToken, DateTimeOffset now)
    {
        account.Address = access.Address;
        account.Name = access.Name ?? access.Address ?? account.Subject;
        account.Label = label;
        account.Groups = access.Groups;
        account.RefreshToken = refreshToken;
        account.CheckedAt = now;
        account.CheckDueAt = now + SsoAccess.Interval;
        account.CheckError = null;
    }

    /// <summary>Takes the access away and ends every session on its next request.</summary>
    private async Task EndAsync(SsoAccount account)
    {
        account.Groups = [];
        account.RefreshToken = null;
        account.CheckError = null;
        if (await users.FindByIdAsync(account.UserId) is { } user)
            Ensure(await users.UpdateSecurityStampAsync(user));
    }

    /// <summary>The providers that are on; one that uses a directory source needs that to be on as well.</summary>
    private IQueryable<SignInTarget> Usable() =>
        from provider in db.SignInProviders.AsNoTracking()
        where provider.Enabled
        join s in db.Sources.AsNoTracking() on provider.SourceId equals s.Id into sources
        from source in sources.DefaultIfEmpty()
        where provider.Kind == SignInKind.Entra ? source.Enabled && source.Kind == DirectoryKind.Entra : provider.SourceId == null
        select new SignInTarget { Provider = provider, Source = source };

    private Task<SignInTarget?> TargetAsync(long provider, CancellationToken ct) => Usable().SingleOrDefaultAsync(t => t.Provider.Id == provider, ct);

    private sealed class SignInTarget
    {
        public required SignInProvider Provider { get; init; }
        /// <summary>Only for Microsoft Entra.</summary>
        public DirectorySource? Source { get; init; }
        public string Name => Source?.Name ?? Provider.Name ?? "";
    }

    private Task<SignInGroup[]> GroupsAsync(long provider, CancellationToken ct) => db.SignInGroups.AsNoTracking().Where(g => g.ProviderId == provider).ToArrayAsync(ct);
    private Task<string[]> GroupIdsAsync(long provider, CancellationToken ct) => db.SignInGroups.AsNoTracking().Where(g => g.ProviderId == provider).Select(g => g.ExternalId).ToArrayAsync(ct);

    private static string Outcome(DirectoryFailure failure) => Msg.TryDecode(failure.Message, out var message) ? message!.Key : "failed";

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not update the account ({string.Join(", ", result.Errors.Select(e => e.Code))}).");
    }
}
