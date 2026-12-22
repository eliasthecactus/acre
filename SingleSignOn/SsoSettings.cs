using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.SingleSignOn;

public sealed record SsoGroupRow(long Id, string Name, ConsoleRole Role, bool Missing);
public sealed record SsoAccountRow(string UserId, string Name, string? Address, ConsoleRole? Role, bool TwoFactor, DateTimeOffset SignedInAt, DateTimeOffset CheckedAt, string? CheckError);

/// <summary>An Entra source and how people sign in with it. A source never used for sign-in has no provider yet.</summary>
public sealed record SsoSourceRow(long SourceId, string Name, bool SourceEnabled, bool Enabled, bool TwoFactor, string? Domains,
    IReadOnlyList<SsoGroupRow> Groups, IReadOnlyList<SsoAccountRow> Accounts);

/// <summary>The settings of single sign-on: which source, which groups give which role, and Acre's own second factor.</summary>
public sealed class SsoSettings(AcreDb db, AuditLog audit, AdministratorService administrators, UserManager<IdentityUser> users, WorkerSignal signal, TimeProvider time)
{
    public const int MaxGroups = 100;

    public async Task<IReadOnlyList<SsoSourceRow>> ListAsync(CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == DirectoryKind.Entra).OrderBy(s => s.Name).ToArrayAsync(ct);
        var providers = await db.SignInProviders.AsNoTracking().ToDictionaryAsync(p => p.SourceId, ct);
        var groups = (await db.SignInGroups.AsNoTracking().OrderBy(g => g.Name).ToArrayAsync(ct)).ToLookup(g => g.ProviderId);
        var known = (await (from item in db.SignInGroups.AsNoTracking()
                            join provider in db.SignInProviders.AsNoTracking() on item.ProviderId equals provider.Id
                            join entry in db.Objects.AsNoTracking() on new { provider.SourceId, item.ExternalId } equals new { entry.SourceId, entry.ExternalId }
                            select new { item.Id, entry.Name, entry.Missing }).ToArrayAsync(ct)).ToDictionary(g => g.Id);
        var accounts = (await (from account in db.SsoAccounts.AsNoTracking()
                               join user in db.Users.AsNoTracking() on account.UserId equals user.Id
                               orderby account.Name
                               select new { Account = account, user.TwoFactorEnabled }).ToArrayAsync(ct)).ToLookup(a => a.Account.ProviderId);
        return sources.Select(source =>
        {
            var provider = providers.GetValueOrDefault(source.Id);
            var own = provider is null ? [] : groups[provider.Id].ToArray();
            return new SsoSourceRow(source.Id, source.Name, source.Enabled, provider?.Enabled == true, provider?.TwoFactor == true, provider?.Domains,
                own.Select(g => new SsoGroupRow(g.Id, known.GetValueOrDefault(g.Id)?.Name ?? g.Name, g.Role, known.GetValueOrDefault(g.Id)?.Missing != false)).ToArray(),
                provider is null ? [] : accounts[provider.Id].Select(a => new SsoAccountRow(a.Account.UserId, a.Account.Name, a.Account.Address,
                    SsoAccess.RoleOf(a.Account.Groups, own),
                    a.TwoFactorEnabled, a.Account.SignedInAt, a.Account.CheckedAt, a.Account.CheckError)).ToArray());
        }).ToArray();
    }

    public async Task<bool> SaveAsync(long sourceId, bool enabled, bool twoFactor, string? domains, string actor, CancellationToken ct)
    {
        var normalized = Domains(domains);
        await using var tx = await db.WriteAsync(ct);
        var (source, provider) = await LoadAsync(sourceId, ct);
        if (enabled && !await db.SignInGroups.AnyAsync(g => g.ProviderId == provider.Id, ct))
            throw new UserError("err.sso-groups");
        if (provider.Id != 0 && (provider.Enabled, provider.TwoFactor, provider.Domains) == (enabled, twoFactor, normalized))
            return false;
        if (provider.Enabled != enabled)
            audit.Record(actor, enabled ? "sso.enable" : "sso.disable", source.Name);
        if (provider.TwoFactor != twoFactor)
            audit.Record(actor, twoFactor ? "sso.two-factor.on" : "sso.two-factor.off", source.Name);
        if (provider.Domains != normalized)
            audit.Record(actor, "sso.domains", $"{source.Name}: {normalized}");
        (provider.Enabled, provider.TwoFactor, provider.Domains) = (enabled, twoFactor, normalized);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Gives a synchronized group a role; a group that already has one changes to the new role.</summary>
    public async Task<string> SetGroupAsync(long sourceId, long groupId, ConsoleRole role, string actor, CancellationToken ct)
    {
        if (!Enum.IsDefined(role))
            throw new UserError("err.role");
        await using var tx = await db.WriteAsync(ct);
        var (source, provider) = await LoadAsync(sourceId, ct);
        var group = await db.Objects.AsNoTracking().SingleOrDefaultAsync(o => o.Id == groupId && o.SourceId == sourceId && o.Kind == ObjectKind.Group && !o.Missing, ct)
            ?? throw new UserError("err.sso-group");
        await db.SaveChangesAsync(ct);
        var entry = await db.SignInGroups.SingleOrDefaultAsync(g => g.ProviderId == provider.Id && g.ExternalId == group.ExternalId, ct);
        if (entry is null)
        {
            if (await db.SignInGroups.CountAsync(g => g.ProviderId == provider.Id, ct) >= MaxGroups)
                throw new UserError("err.sso-many", MaxGroups);
            db.SignInGroups.Add(entry = new SignInGroup { ProviderId = provider.Id, ExternalId = group.ExternalId });
        }
        entry.Name = group.Name.Length > 256 ? group.Name[..256] : group.Name;
        entry.Role = role;
        audit.Record(actor, "sso.group.set", $"{source.Name}: {group.Name}: {role}");
        await db.SaveChangesAsync(ct);
        await RecheckAsync(provider.Id, ct);
        await tx.CommitAsync(ct);
        signal.RequestAccess();
        return group.Name;
    }

    public async Task<string> RemoveGroupAsync(long id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var entry = await db.SignInGroups.SingleOrDefaultAsync(g => g.Id == id, ct) ?? throw new UserError("err.sso-group");
        var provider = await db.SignInProviders.SingleAsync(p => p.Id == entry.ProviderId, ct);
        if (provider.Enabled && await db.SignInGroups.CountAsync(g => g.ProviderId == provider.Id, ct) == 1)
            throw new UserError("err.sso-groups");
        db.SignInGroups.Remove(entry);
        audit.Record(actor, "sso.group.remove", $"{await db.Sources.Where(s => s.Id == provider.SourceId).Select(s => s.Name).SingleAsync(ct)}: {entry.Name}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return entry.Name;
    }

    /// <summary>For someone who lost the authenticator: the next sign-in sets up a new one. Ends their sessions.</summary>
    public async Task<string> ResetFactorAsync(string userId, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        if (userId == actor)
            throw new UserError("err.admin-self");
        if (await db.SsoAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.UserId == userId, ct) is not { } account || await users.FindByIdAsync(userId) is not { } user)
            throw new UserError("err.admin-missing");
        await administrators.ClearFactorAsync(user);
        audit.Record(actor, "admin.mfa.remove", account.Label);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return account.Label;
    }

    private Task<int> RecheckAsync(long provider, CancellationToken ct) =>
        db.SsoAccounts.Where(a => a.ProviderId == provider).ExecuteUpdateAsync(s => s.SetProperty(a => a.CheckDueAt, time.GetUtcNow()), ct);

    private async Task<(DirectorySource Source, SignInProvider Provider)> LoadAsync(long sourceId, CancellationToken ct)
    {
        var source = await db.Sources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sourceId && s.Kind == DirectoryKind.Entra, ct) ?? throw new UserError("err.sso-source");
        var provider = await db.SignInProviders.SingleOrDefaultAsync(p => p.SourceId == sourceId, ct);
        if (provider is null)
            db.SignInProviders.Add(provider = new SignInProvider { SourceId = sourceId });
        return (source, provider);
    }

    internal static string? Domains(string? value)
    {
        var domains = (value ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.TrimStart('@').ToLowerInvariant()).Distinct().ToArray();
        foreach (var domain in domains)
            if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.Contains('.'))
                throw new UserError("err.sso-domain", domain.Length > 60 ? domain[..60] : domain);
        var joined = string.Join(',', domains);
        return joined.Length == 0 ? null : joined.Length <= 1000 ? joined : throw new UserError("err.sso-domain", "…");
    }
}
