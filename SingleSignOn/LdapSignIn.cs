using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Acre.Certificates;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Novell.Directory.Ldap;

namespace Acre.SingleSignOn;

public sealed record DirectoryGroup(string Id, string Name, string Dn);

/// <param name="Subject">The ID the directory never changes, unlike the DN or the address.</param>
internal sealed record LdapPerson(string Subject, string Dn, string? Name, string? Address, bool Active);

/// <summary>
/// Sign-in with the password of a directory: Active Directory, or another LDAP server such as OpenLDAP. Acre finds the person
/// with its own account and tries the password on a separate connection. Later checks need only Acre's account.
/// </summary>
public sealed class LdapSignIn(SecretBox secrets, TrustStore trust)
{
    private const int PickerSize = 50, MaxDepth = 10, MaxNested = 2000;
    private const string InChain = "1.2.840.113556.1.4.1941";
    private const string LdapGroups = "(|(objectClass=groupOfNames)(objectClass=groupOfUniqueNames)(objectClass=groupOfMembers)(objectClass=posixGroup))";
    // The first one the server has. 389 Directory Server always has its own and may gain an entryUUID later, so that comes second.
    private static readonly string[] LdapIds = ["nsUniqueId", "entryUUID"];
    // In this order: whoever may edit their own address must not get in the way of someone else's user name.
    private static readonly string[] AdNames = ["sAMAccountName", "userPrincipalName", "mail"], LdapNames = ["uid", "mail"];
    private static readonly string[] AdFields = [.. AdNames, "objectGUID", "objectSid", "primaryGroupID", "userAccountControl", "accountExpires", "displayName", "cn"];
    private static readonly string[] LdapFields = [.. LdapNames, .. LdapIds, "displayName", "cn", "pwdAccountLockedTime", "nsAccountLock"];
    private static readonly LdapControl DomainScope = new("1.2.840.113556.1.4.1339", true, null!);

    public static bool Handles(SignInKind kind) => kind is SignInKind.ActiveDirectory or SignInKind.Ldap;

    /// <summary>Whether the server answers, accepts Acre's account and lets it read what a sign-in needs.</summary>
    public async Task TestAsync(SignInProvider provider, CancellationToken ct)
    {
        using var connection = await ConnectAsync(provider, ct);
        var person = await SearchAsync(connection, provider, provider.UserBase!, People(provider), Fields(provider), 1, ct);
        if (person.Count == 0)
            throw new DirectoryFailure("ldap.no-people");
        _ = Person(provider, person[0]);
        var group = await SearchAsync(connection, provider, GroupBase(provider), Groups(provider), IdFields(provider), 1, ct);
        if (group.Count == 0)
            throw new DirectoryFailure("ldap.no-groups");
        _ = Id(provider, group[0]);
    }

    /// <summary>The groups whose name contains the text.</summary>
    public async Task<IReadOnlyList<DirectoryGroup>> FindGroupsAsync(SignInProvider provider, string? text, CancellationToken ct)
    {
        using var connection = await ConnectAsync(provider, ct);
        var name = string.IsNullOrWhiteSpace(text) ? "(cn=*)" : $"(cn=*{Escape(text.Trim())}*)";
        return (await SearchAsync(connection, provider, GroupBase(provider), $"(&{Groups(provider)}{name})", [.. IdFields(provider), "cn"], PickerSize, ct))
            .Select(e => Group(provider, e)).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task<DirectoryGroup?> GroupAsync(SignInProvider provider, string? id, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id) || ById(provider, id) is not { } filter)
            return null;
        using var connection = await ConnectAsync(provider, ct);
        var found = await SearchAsync(connection, provider, GroupBase(provider), $"(&{Groups(provider)}{filter})", [.. IdFields(provider), "cn"], 0, ct);
        return found.Count == 1 ? Group(provider, found[0]) : null;
    }

    /// <summary>The one person with this user name or address, or null.</summary>
    internal async Task<LdapPerson?> FindAsync(SignInProvider provider, string name, CancellationToken ct)
    {
        var names = AdNames;
        if (provider.Kind != SignInKind.ActiveDirectory)
            names = LdapNames;
        // DOMAIN\name, as in Windows. An address stays as it is: the caller has compared it with the local accounts.
        else if (!name.Contains('@'))
            name = name[(name.IndexOf('\\') + 1)..];
        if (name.Length == 0)
            return null;
        using var connection = await ConnectAsync(provider, ct);
        var value = Escape(name);
        var found = await SearchAsync(connection, provider, provider.UserBase!, $"(&{People(provider)}(|{string.Concat(names.Select(n => $"({n}={value})"))}))", Fields(provider), 0, ct);
        foreach (var attribute in names)
        {
            var matches = found.Where(e => Values(e, attribute).Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
                throw new DirectoryFailure("ldap.ambiguous");
            if (matches.Length == 1)
                return Person(provider, matches[0]);
        }
        return null;
    }

    /// <summary>Whether this is the person's password. The directory counts wrong ones as it does everywhere else.</summary>
    internal async Task<bool> AcceptsAsync(SignInProvider provider, string dn, string password, CancellationToken ct)
    {
        try
        {
            using var connection = await OpenAsync(provider, dn, password, ct);
            return true;
        }
        catch (PasswordRejected) { return false; }
    }

    /// <summary>Asks for the account and which of these groups it is in, nested ones included.</summary>
    internal async Task<AccountAccess> CheckAsync(SignInProvider provider, string subject, IReadOnlyCollection<string> groups, CancellationToken ct)
    {
        if (ById(provider, subject) is not { } filter)
            return AccountAccess.None;
        using var connection = await ConnectAsync(provider, ct);
        var found = await SearchAsync(connection, provider, provider.UserBase!, $"(&{People(provider)}{filter})", Fields(provider), 0, ct);
        if (found.Count != 1 || Person(provider, found[0]) is not { Active: true } person)
            return AccountAccess.None;
        var asked = groups.Where(g => ById(provider, g) is not null).ToHashSet(StringComparer.Ordinal);
        var memberOf = asked.Count == 0 ? []
            : provider.Kind == SignInKind.ActiveDirectory ? await AdGroupsAsync(connection, provider, found[0], asked, ct)
            : await LdapGroupsAsync(connection, provider, found[0], asked, ct);
        return new AccountAccess(true, AppApi.Text(person.Name, 256), AppApi.Text(person.Address, 320), memberOf);
    }

    /// <summary>The domain controller follows nested groups itself. It leaves out the primary group, usually Domain Users.</summary>
    private static async Task<string[]> AdGroupsAsync(LdapConnection connection, SignInProvider provider, LdapEntry person, HashSet<string> asked, CancellationToken ct)
    {
        var memberOf = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<string> { person.Dn };
        if (person.GetBytesValueOrDefault("objectSid") is { Length: >= 12 } sid &&
            uint.TryParse(person.GetStringValueOrDefault("primaryGroupID"), NumberStyles.None, CultureInfo.InvariantCulture, out var primary))
        {
            var primarySid = sid.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(primarySid.AsSpan(primarySid.Length - 4), primary);
            foreach (var group in await SearchAsync(connection, provider, GroupBase(provider), $"(&{Groups(provider)}(objectSid={Escape(primarySid)}))", IdFields(provider), 0, ct))
            {
                memberOf.Add(Id(provider, group));
                members.Add(group.Dn);
            }
        }
        var filter = $"(&{Groups(provider)}(|{string.Concat(asked.Select(g => ById(provider, g)))})(|{string.Concat(members.Select(m => $"(member:{InChain}:={Escape(m)})"))}))";
        foreach (var group in await SearchAsync(connection, provider, GroupBase(provider), filter, IdFields(provider), 0, ct))
            memberOf.Add(Id(provider, group));
        return asked.Where(memberOf.Contains).ToArray();
    }

    /// <summary>Other servers know only direct members, so this walks up group by group.</summary>
    private static async Task<string[]> LdapGroupsAsync(LdapConnection connection, SignInProvider provider, LdapEntry person, HashSet<string> asked, CancellationToken ct)
    {
        var memberOf = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { person.Dn };
        string[] level = [person.Dn];
        var byName = string.Concat(Values(person, "uid").Select(u => $"(memberUid={Escape(u)})"));
        for (var depth = 0; depth < MaxDepth && level.Length > 0 && !asked.IsSubsetOf(memberOf); depth++)
        {
            var next = new List<string>();
            foreach (var part in level.Chunk(50))
            {
                var members = string.Concat(part.Select(Escape).Select(m => $"(member={m})(uniqueMember={m})"));
                foreach (var group in await SearchAsync(connection, provider, GroupBase(provider), $"(&{LdapGroups}(|{members}{byName}))", IdFields(provider), 0, ct))
                {
                    if (!seen.Add(group.Dn))
                        continue;
                    if (seen.Count > MaxNested)
                        throw new DirectoryFailure("ldap.too-many");
                    memberOf.Add(Id(provider, group));
                    next.Add(group.Dn);
                }
            }
            byName = "";
            level = [.. next];
        }
        return asked.Where(memberOf.Contains).ToArray();
    }

    private static string GroupBase(SignInProvider provider) => provider.GroupBase ?? provider.UserBase!;
    private static bool IsAd(SignInProvider provider) => provider.Kind == SignInKind.ActiveDirectory;
    private static string People(SignInProvider provider) => IsAd(provider) ? "(&(objectCategory=person)(objectClass=user))" : "(|(objectClass=person)(objectClass=posixAccount))";
    private static string Groups(SignInProvider provider) => IsAd(provider) ? "(objectClass=group)" : LdapGroups;
    private static string[] Fields(SignInProvider provider) => IsAd(provider) ? AdFields : LdapFields;
    private static string[] IdFields(SignInProvider provider) => IsAd(provider) ? ["objectGUID"] : LdapIds;

    private static string? ById(SignInProvider provider, string id) => !IsAd(provider) ? $"(|{string.Concat(LdapIds.Select(i => $"({i}={Escape(id)})"))})"
        : Guid.TryParseExact(id, "D", out var guid) ? $"(objectGUID={Escape(guid.ToByteArray())})" : null;

    private static string Id(SignInProvider provider, LdapEntry entry)
    {
        if (!IsAd(provider))
            return LdapIds.Select(i => entry.GetStringValueOrDefault(i)).FirstOrDefault(v => v is { Length: > 0 and <= 255 }) ?? throw new DirectoryFailure("ldap.id-missing");
        return entry.GetBytesValueOrDefault("objectGUID") is { Length: 16 } bytes ? new Guid(bytes).ToString("D") : throw new DirectoryFailure("ldap.id-missing");
    }

    private static DirectoryGroup Group(SignInProvider provider, LdapEntry entry) => new(Id(provider, entry), entry.GetStringValueOrDefault("cn") ?? entry.Dn, entry.Dn);

    private static LdapPerson Person(SignInProvider provider, LdapEntry entry)
    {
        string? Text(string attribute) => entry.GetStringValueOrDefault(attribute) is { Length: > 0 } value ? value : null;
        var address = Text("mail") ?? (IsAd(provider) ? Text("userPrincipalName") ?? Text("sAMAccountName") : Text("uid"));
        return new(Id(provider, entry), entry.Dn, Text("displayName") ?? Text("cn"), address, IsAd(provider) ? AdActive(entry) : LdapActive(entry));
    }

    private static bool AdActive(LdapEntry entry)
    {
        // Unreadable must not look the same as not disabled.
        if (!uint.TryParse(entry.GetStringValueOrDefault("userAccountControl"), NumberStyles.None, CultureInfo.InvariantCulture, out var flags))
            throw new DirectoryFailure("ldap.status-missing");
        var expired = long.TryParse(entry.GetStringValueOrDefault("accountExpires"), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
            ticks is > 0 and < long.MaxValue && ticks <= DateTimeOffset.UtcNow.ToFileTime();
        return (flags & 2) == 0 && !expired;
    }

    // Locked until an administrator unlocks it: year 0 in OpenLDAP's password policy. A lock after wrong passwords ends by itself.
    private static bool LdapActive(LdapEntry entry) =>
        entry.GetStringValueOrDefault("pwdAccountLockedTime")?.StartsWith("0000", StringComparison.Ordinal) != true &&
        !string.Equals(entry.GetStringValueOrDefault("nsAccountLock"), "true", StringComparison.OrdinalIgnoreCase);

    private static string[] Values(LdapEntry entry, string attribute) => entry.GetOrDefault(attribute)?.StringValueArray ?? [];

    /// <summary>A value in a filter, every byte escaped that could mean something there.</summary>
    internal static string Escape(string value) => Escape(Encoding.UTF8.GetBytes(value));

    private static string Escape(byte[] value)
    {
        var text = new StringBuilder(value.Length * 3);
        foreach (var part in value)
            if (char.IsAsciiLetterOrDigit((char)part)) text.Append((char)part);
            else text.Append('\\').Append(part.ToString("x2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    private async Task<LdapConnection> ConnectAsync(SignInProvider provider, CancellationToken ct)
    {
        string password;
        try { password = secrets.Unprotect(provider.Secret ?? ""); }
        catch (Exception e) when (e is CryptographicException or FormatException) { throw new DirectoryFailure("ldap.secret-unreadable"); }
        try { return await OpenAsync(provider, provider.ClientId!, password, ct); }
        catch (PasswordRejected) { throw new DirectoryFailure("ldap.bind-rejected"); }
    }

    private async Task<LdapConnection> OpenAsync(SignInProvider provider, string name, string password, CancellationToken ct)
    {
        var (host, port, startTls) = Server(provider.Authority) ?? throw new DirectoryFailure("ldap.connection-failed");
        var rejected = false;
        try
        {
            return await LdapChannel.OpenAsync(trust, host, port, startTls, name, password, code =>
            {
                // Besides a wrong password: no password set, locked by a policy, or not allowed to sign in this way.
                rejected = code is LdapException.InvalidCredentials or LdapException.InappropriateAuthentication or LdapException.ConstraintViolation or LdapException.UnwillingToPerform;
                return Failure(code);
            }, "ldap.tls-failed", ct);
        }
        catch (DirectoryFailure) when (rejected) { throw new PasswordRejected(); }
    }

    private sealed class PasswordRejected : Exception;

    /// <summary>Takes apart ldaps://host or ldap://host, each with an optional port; null for anything else.</summary>
    internal static (string Host, int Port, bool StartTls)? Server(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("ldap" or "ldaps") || uri.UserInfo.Length > 0 ||
            uri.PathAndQuery is not ("" or "/") || uri.Fragment.Length > 0 || Uri.CheckHostName(uri.DnsSafeHost) == UriHostNameType.Unknown)
            return null;
        var startTls = uri.Scheme == "ldap";
        return (uri.DnsSafeHost, uri.Port > 0 ? uri.Port : startTls ? 389 : 636, startTls);
    }

    /// <param name="limit">Stops after this many without complaining; 0 for all of them.</param>
    private static async Task<List<LdapEntry>> SearchAsync(LdapConnection connection, SignInProvider provider, string dn, string filter, string[] fields, int limit, CancellationToken ct)
    {
        var constraints = new LdapSearchConstraints { TimeLimit = LdapChannel.OperationTimeoutMs, ServerTimeLimit = 9, MaxResults = limit, ReferralFollowing = false };
        if (IsAd(provider))
            constraints.SetControls([DomainScope]);
        var entries = new List<LdapEntry>();
        try
        {
            var queue = await connection.SearchAsync(dn, LdapConnection.ScopeSub, filter, fields, false, null!, constraints, ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                switch (queue.GetResponse())
                {
                    case LdapSearchResult result: entries.Add(result.Entry); break;
                    case LdapSearchResultReference: break; // Another server's part of the tree.
                    case LdapResponse { ResultCode: LdapException.Success }: return entries;
                    case LdapResponse { ResultCode: LdapException.SizeLimitExceeded } when limit > 0: return entries;
                    case LdapResponse end: throw Failure(end.ResultCode);
                    default: throw new DirectoryFailure("ldap.connection-failed");
                }
            }
        }
        catch (LdapException error)
        {
            ct.ThrowIfCancellationRequested();
            throw Failure(error.ResultCode);
        }
    }

    private static DirectoryFailure Failure(int code) => new(code switch
    {
        LdapException.InvalidCredentials => "ldap.bind-rejected",
        LdapException.InsufficientAccessRights or LdapException.StrongAuthRequired => "ldap.access-denied",
        LdapException.NoSuchObject or LdapException.InvalidDnSyntax or LdapException.Referral => "ldap.base-missing",
        LdapException.SizeLimitExceeded or LdapException.AdminLimitExceeded => "ldap.too-many",
        LdapException.TimeLimitExceeded or LdapException.LdapTimeout or LdapException.Busy or LdapException.Unavailable => "ldap.unavailable",
        LdapException.ServerDown or LdapException.ConnectError => "ldap.connection-failed",
        _ => "ldap.operation-failed"
    });
}

/// <summary>
/// Stops guessing directory passwords through Acre. Local accounts have this in the database; someone who has never signed in
/// has no account there yet.
/// </summary>
public sealed class PasswordGuard(TimeProvider time)
{
    public const int Limit = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (int Count, DateTimeOffset Until)> attempts = new(StringComparer.Ordinal);

    /// <summary>Counts an attempt before it is made, so that many at once do not slip through. False when there were too many.</summary>
    public bool TryBegin(string person)
    {
        lock (attempts)
        {
            var now = time.GetUtcNow();
            if (attempts.Count > 1000)
                foreach (var old in attempts.Where(a => a.Value.Until <= now).Select(a => a.Key).ToArray())
                    attempts.Remove(old);
            var (count, until) = attempts.TryGetValue(person, out var known) && known.Until > now ? known : (0, now + Window);
            if (count >= Limit)
                return false;
            attempts[person] = (count + 1, until);
            return true;
        }
    }

    public void Clear(string person)
    {
        lock (attempts) attempts.Remove(person);
    }
}
