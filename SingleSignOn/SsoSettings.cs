using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.SingleSignOn;

public sealed record SsoGroupRow(long Id, string Name, ConsoleRole Role, bool Missing);
public sealed record SsoAccountRow(string UserId, string Name, string? Address, ConsoleRole? Role, bool TwoFactor, DateTimeOffset SignedInAt, DateTimeOffset CheckedAt, string? CheckError, bool Renews);

/// <summary>
/// One way to sign in. <paramref name="Key"/> names it in forms: "s" and the ID of an Entra source, which may not be used for
/// sign-in yet, or "p" and the ID of a provider configured here.
/// </summary>
/// <param name="Available">False when the directory source it uses is disabled.</param>
public sealed record SsoProviderRow(string Key, SignInKind Kind, string Name, bool Available, bool Enabled, bool TwoFactor, string? Domains,
    ProviderInput? Connection, bool HasSecret, IReadOnlyList<SsoGroupRow> Groups, IReadOnlyList<SsoAccountRow> Accounts);

/// <summary>
/// How to reach Keycloak, authentik or a directory; for that the client is the account Acre reads with. An empty secret keeps the
/// stored one.
/// </summary>
public sealed record ProviderInput(SignInKind Kind, string? Name, string? Authority, string? ClientId, string? Secret, string? GroupsClaim, string? UserBase = null, string? GroupBase = null);

/// <summary>The settings of single sign-on: which source, which groups give which role, and Acre's own second factor.</summary>
public sealed class SsoSettings(AcreDb db, AuditLog audit, AdministratorService administrators, UserManager<IdentityUser> users, WorkerSignal signal, SecretBox secrets, LdapSignIn ldap, TimeProvider time)
{
    public const int MaxGroups = 100;

    public async Task<IReadOnlyList<SsoProviderRow>> ListAsync(CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == DirectoryKind.Entra).OrderBy(s => s.Name).ToArrayAsync(ct);
        var providers = await db.SignInProviders.AsNoTracking().OrderBy(p => p.Name).ToArrayAsync(ct);
        var groups = (await db.SignInGroups.AsNoTracking().OrderBy(g => g.Name).ToArrayAsync(ct)).ToLookup(g => g.ProviderId);
        var known = (await (from item in db.SignInGroups.AsNoTracking()
                            join provider in db.SignInProviders.AsNoTracking() on item.ProviderId equals provider.Id
                            join entry in db.Objects.AsNoTracking() on new { Source = provider.SourceId, item.ExternalId } equals new { Source = (long?)entry.SourceId, entry.ExternalId }
                            select new { item.Id, entry.Name, entry.Missing }).ToArrayAsync(ct)).ToDictionary(g => g.Id);
        var accounts = (await (from account in db.SsoAccounts.AsNoTracking()
                               join user in db.Users.AsNoTracking() on account.UserId equals user.Id
                               orderby account.Name
                               select new { Account = account, user.TwoFactorEnabled }).ToArrayAsync(ct)).ToLookup(a => a.Account.ProviderId);

        SsoProviderRow Row(string key, SignInProvider? provider, DirectorySource? source)
        {
            var own = provider is null ? [] : groups[provider.Id].ToArray();
            return new SsoProviderRow(key, provider?.Kind ?? SignInKind.Entra, source?.Name ?? provider?.Name ?? "", source?.Enabled ?? true,
                provider?.Enabled == true, provider?.TwoFactor == true, provider?.Domains,
                source is null && provider is not null ? new ProviderInput(provider.Kind, provider.Name, provider.Authority, provider.ClientId, null, provider.GroupsClaim, provider.UserBase, provider.GroupBase) : null,
                provider?.Secret is not null,
                own.Select(g => new SsoGroupRow(g.Id, known.GetValueOrDefault(g.Id)?.Name ?? g.Name, g.Role, source is not null && known.GetValueOrDefault(g.Id)?.Missing != false)).ToArray(),
                provider is null ? [] : accounts[provider.Id].Select(a => new SsoAccountRow(a.Account.UserId, a.Account.Name, a.Account.Address,
                    SsoAccess.RoleOf(a.Account.Groups, own), a.TwoFactorEnabled, a.Account.SignedInAt, a.Account.CheckedAt, a.Account.CheckError,
                    source is not null || LdapSignIn.Handles(provider.Kind) || a.Account.RefreshToken is not null || a.Account.Groups.Length == 0)).ToArray());
        }

        return sources.Select(s => Row($"s{s.Id}", providers.FirstOrDefault(p => p.SourceId == s.Id), s))
            .Concat(providers.Where(p => p.SourceId is null).Select(p => Row($"p{p.Id}", p, null))).ToArray();
    }

    /// <summary>Adds Keycloak, authentik or a directory, or changes how to reach it. Returns it for a connection test.</summary>
    public async Task<SignInProvider> SaveProviderAsync(string? key, ProviderInput input, string actor, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (name is not { Length: > 0 and <= 100 })
            throw new UserError("err.sso-name");
        var directory = LdapSignIn.Handles(input.Kind);
        var authority = directory ? Server(input.Authority) : Authority(input.Authority);
        var client = input.ClientId?.Trim();
        if (client is not { Length: > 0 and <= 256 })
            throw new UserError(directory ? "err.sso-bind" : "err.sso-client");
        var (userBase, groupBase) = directory ? (Base(input.UserBase) ?? throw new UserError("err.sso-base"), Base(input.GroupBase)) : (null, null);
        var claim = string.IsNullOrWhiteSpace(input.GroupsClaim) ? OpenIdSignIn.DefaultGroupsClaim : input.GroupsClaim.Trim();
        if (claim.Length > 100)
            throw new UserError("err.sso-claim");
        await using var tx = await db.WriteAsync(ct);
        SignInProvider provider;
        if (string.IsNullOrEmpty(key))
        {
            if (input.Kind is not (SignInKind.Keycloak or SignInKind.Authentik or SignInKind.ActiveDirectory or SignInKind.Ldap))
                throw new UserError("err.sso-source");
            db.SignInProviders.Add(provider = new SignInProvider { Kind = input.Kind });
        }
        else
        {
            provider = (await LoadAsync(key, ct)).Provider;
            if (provider.SourceId is not null || provider.Kind != input.Kind)
                throw new UserError("err.sso-source");
        }
        // The IDs of the accounts only mean something at the issuer that gave them. A directory keeps them on another server.
        if (!directory && provider.Id != 0 && provider.Authority != authority && await db.SsoAccounts.AnyAsync(a => a.ProviderId == provider.Id, ct))
            throw new UserError("err.sso-issuer-used");
        // The name tells accounts apart that have the same address.
        if (await db.SignInProviders.AnyAsync(p => p.Id != provider.Id && p.Name!.ToLower() == name.ToLower(), ct) ||
            await db.Sources.AnyAsync(s => s.Kind == DirectoryKind.Entra && s.Name.ToLower() == name.ToLower(), ct))
            throw new UserError("err.sso-name-used");
        if (!string.IsNullOrEmpty(input.Secret))
            provider.Secret = secrets.Protect(input.Secret);
        else if (provider.Secret is null || provider.Authority != authority)
            // A stored secret never goes to a new address.
            throw new UserError(directory ? "err.sso-bind-secret" : "err.sso-secret");
        audit.Record(actor, provider.Id == 0 ? "sso.provider.add" : "sso.provider.change", $"{name}: {authority}");
        (provider.Name, provider.Authority, provider.ClientId, provider.GroupsClaim) = (name, authority, client, directory ? null : claim);
        (provider.UserBase, provider.GroupBase) = (userBase, groupBase);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return provider;
    }

    /// <summary>Removes a provider nobody has signed in with yet. The audit log needs the accounts of the others.</summary>
    public async Task<string> RemoveProviderAsync(string? key, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var (name, provider) = await LoadAsync(key, ct);
        if (provider.SourceId is not null)
            throw new UserError("err.sso-source");
        if (await db.SsoAccounts.AnyAsync(a => a.ProviderId == provider.Id, ct))
            throw new UserError("err.sso-provider-used");
        db.SignInProviders.Remove(provider);
        audit.Record(actor, "sso.provider.remove", name);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return name;
    }

    /// <summary>The address of a directory server; without a scheme it means LDAPS.</summary>
    internal static string Server(string? value)
    {
        var text = (value ?? "").Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "ldaps://" + text;
        if (LdapSignIn.Server(text) is not { } server || text.Length > 300)
            throw new UserError("err.sso-server");
        var host = server.Host.Contains(':') ? $"[{server.Host}]" : server.Host.ToLowerInvariant();
        return (server.StartTls ? "ldap://" : "ldaps://") + host + (server.Port == (server.StartTls ? 389 : 636) ? "" : $":{server.Port}");
    }

    private static string? Base(string? value) => value?.Trim() is { Length: > 0 } text
        ? text.Length <= 1000 && text.Contains('=') ? text : throw new UserError("err.sso-base") : null;

    /// <summary>The issuer address, also when someone pastes the address of the metadata.</summary>
    internal static string Authority(string? value)
    {
        const string metadata = "/.well-known/openid-configuration";
        var text = (value ?? "").Trim();
        if (text.EndsWith(metadata, StringComparison.OrdinalIgnoreCase))
            text = text[..^metadata.Length];
        return AppApi.TryBaseUri(text, out var uri) && uri.AbsoluteUri.Length <= 2048 ? uri.AbsoluteUri.TrimEnd('/') : throw new UserError("err.sso-authority");
    }

    public async Task<bool> SaveAsync(string? key, bool enabled, bool twoFactor, string? domains, string actor, CancellationToken ct)
    {
        var normalized = Domains(domains);
        await using var tx = await db.WriteAsync(ct);
        var (title, provider) = await LoadAsync(key, ct);
        if (enabled && !await db.SignInGroups.AnyAsync(g => g.ProviderId == provider.Id, ct))
            throw new UserError("err.sso-groups");
        if (provider.Id != 0 && (provider.Enabled, provider.TwoFactor, provider.Domains) == (enabled, twoFactor, normalized))
            return false;
        if (provider.Enabled != enabled)
            audit.Record(actor, enabled ? "sso.enable" : "sso.disable", title);
        if (provider.TwoFactor != twoFactor)
            audit.Record(actor, twoFactor ? "sso.two-factor.on" : "sso.two-factor.off", title);
        if (provider.Domains != normalized)
            audit.Record(actor, "sso.domains", $"{title}: {normalized}");
        (provider.Enabled, provider.TwoFactor, provider.Domains) = (enabled, twoFactor, normalized);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Gives a group a role; a group that already has one changes to the new role. For Entra the value is the ID of a synchronized
    /// group, for a directory the ID of the group there, for the others the name as the provider sends it.
    /// </summary>
    public async Task<string> SetGroupAsync(string? key, string? value, ConsoleRole role, string actor, CancellationToken ct)
    {
        if (!Enum.IsDefined(role))
            throw new UserError("err.role");
        // Asked before the lock: the directory can take a while.
        var inDirectory = key?.StartsWith('p') == true && (await LoadAsync(key, ct)).Provider is var known && LdapSignIn.Handles(known.Kind)
            ? await ldap.GroupAsync(known, value, ct) ?? throw new UserError("err.sso-group") : null;
        await using var tx = await db.WriteAsync(ct);
        var (title, provider) = await LoadAsync(key, ct);
        (string ExternalId, string Name) group;
        if (provider.SourceId is { } sourceId)
        {
            var found = long.TryParse(value, out var id)
                ? await db.Objects.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.SourceId == sourceId && o.Kind == ObjectKind.Group && !o.Missing, ct) : null;
            group = found is null ? throw new UserError("err.sso-group") : (found.ExternalId, found.Name);
        }
        else if (inDirectory is not null)
            group = (inDirectory.Id, inDirectory.Name);
        else
            group = value?.Trim() is { Length: > 0 and <= 256 } name ? (name, name) : throw new UserError("err.sso-group-name");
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
        audit.Record(actor, "sso.group.set", $"{title}: {group.Name}: {role}");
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
        var name = provider.Name ?? await db.Sources.Where(s => s.Id == provider.SourceId).Select(s => s.Name).SingleAsync(ct);
        audit.Record(actor, "sso.group.remove", $"{name}: {entry.Name}");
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

    private async Task<(string Name, SignInProvider Provider)> LoadAsync(string? key, CancellationToken ct)
    {
        if (key is not { Length: > 1 } || !long.TryParse(key.AsSpan(1), out var id))
            throw new UserError("err.sso-source");
        if (key[0] == 'p')
            return await db.SignInProviders.SingleOrDefaultAsync(p => p.Id == id && p.SourceId == null, ct) is { } own
                ? (own.Name ?? "", own) : throw new UserError("err.sso-source");
        var source = key[0] == 's' ? await db.Sources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.Kind == DirectoryKind.Entra, ct) : null;
        if (source is null)
            throw new UserError("err.sso-source");
        var provider = await db.SignInProviders.SingleOrDefaultAsync(p => p.SourceId == id, ct);
        if (provider is null)
            db.SignInProviders.Add(provider = new SignInProvider { Kind = SignInKind.Entra, SourceId = id });
        return (source.Name, provider);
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
