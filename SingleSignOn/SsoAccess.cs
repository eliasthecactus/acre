using System.Security.Cryptography;
using System.Text;
using Acre.Administration;
using Acre.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.SingleSignOn;

/// <summary>What an account that signs in through a provider may do right now.</summary>
/// <param name="Role">The highest role of its groups; null without access.</param>
/// <param name="TwoFactor">Whether the session also has to pass Acre's own code.</param>
public sealed record SsoGrant(ConsoleRole? Role, bool TwoFactor, string Label, string ProviderName);

/// <summary>
/// Works out the role of an SSO account from the current settings on every request, so a removed group, a changed role or a
/// provider that was turned off applies at once, whatever the background check is doing.
/// </summary>
public static class SsoAccess
{
    /// <summary>How often the provider is asked again while someone is signed in.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    /// <summary>How soon a check that failed is tried again.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(2);
    /// <summary>How long access lasts without the provider confirming it, such as during an outage.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);
    /// <summary>The lifetime of a session, after which an account no longer needs checks.</summary>
    public static readonly TimeSpan Session = TimeSpan.FromHours(8);

    /// <summary>
    /// The name of the user behind an SSO account. Local names are addresses, so without an @ the two never meet. Only Microsoft's
    /// IDs are known to be short and plain; authentik can even be set to send the address.
    /// </summary>
    public static string UserName(long provider, string subject) =>
        $"sso-{provider}-{(Guid.TryParseExact(subject, "D", out _) ? subject : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject))))}";
    public static bool IsSso(IdentityUser user) => user.UserName?.Contains('@') != true;

    /// <summary>The higher role wins.</summary>
    public static ConsoleRole? RoleOf(IEnumerable<string> memberOf, IEnumerable<SignInGroup> groups)
    {
        // Exactly: two groups at a provider may differ only in upper and lower case.
        var ids = memberOf.ToHashSet(StringComparer.Ordinal);
        return groups.Where(g => ids.Contains(g.ExternalId) && Enum.IsDefined(g.Role)).Select(g => (ConsoleRole?)g.Role).Max();
    }

    /// <summary>The grant of an SSO account, or null when the user is a local account.</summary>
    public static async Task<SsoGrant?> GrantAsync(AcreDb db, string userId, DateTimeOffset now, CancellationToken ct = default)
    {
        var found = await (from account in db.SsoAccounts.AsNoTracking()
                           where account.UserId == userId
                           join provider in db.SignInProviders.AsNoTracking() on account.ProviderId equals provider.Id
                           join s in db.Sources.AsNoTracking() on provider.SourceId equals s.Id into sources
                           from source in sources.DefaultIfEmpty()
                           select new { account.Groups, account.CheckedAt, account.Label, provider.Id, provider.Enabled, provider.TwoFactor, SourceEnabled = provider.SourceId == null || source.Enabled, Name = source.Name ?? provider.Name ?? "" }).SingleOrDefaultAsync(ct);
        if (found is null)
            return null;
        var valid = found.Enabled && found.SourceEnabled && now - found.CheckedAt < Grace;
        var role = valid ? RoleOf(found.Groups, await db.SignInGroups.AsNoTracking().Where(g => g.ProviderId == found.Id).ToArrayAsync(ct)) : null;
        return new SsoGrant(role, found.TwoFactor, found.Label, found.Name);
    }
}

/// <summary>Local accounts need a unique address as before; the user behind an SSO account has none.</summary>
internal sealed class ConsoleUserValidator(IdentityErrorDescriber errors) : UserValidator<IdentityUser>(errors)
{
    public override Task<IdentityResult> ValidateAsync(UserManager<IdentityUser> manager, IdentityUser user) =>
        SsoAccess.IsSso(user) && user is { Email: null, PasswordHash: null, UserName: { } name } && name.StartsWith("sso-", StringComparison.Ordinal)
            ? Task.FromResult(IdentityResult.Success)
            : base.ValidateAsync(manager, user);
}
