using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;

namespace Acre.Directory;

internal sealed class AdDsConnector(SecretBox secrets, TrustStore trust) : IDirectoryConnector
{
    private const int PageSize = 500;
    private const int OperationTimeoutMs = LdapChannel.OperationTimeoutMs;
    private const string Groups = "(objectClass=group)";
    private const string Accounts = "(objectClass=user)";
    private const string AnyObject = "(objectClass=*)";
    private const string MemberRange = "member;range=";
    private static readonly string[] PrincipalFields = ["objectGUID", "objectClass", "objectSid", "displayName", "name", "mail", "userAccountControl", "primaryGroupID", "preferredLanguage", "sAMAccountName", "givenName", "sn",
        "lastLogonTimestamp", "whenCreated", "accountExpires"];
    private static readonly string[] GroupFields = ["objectGUID", "objectSid", "displayName", "name", "uSNChanged", "member;range=0-*", "nTSecurityDescriptor"];
    private static readonly LdapControl DomainScope = new("1.2.840.113556.1.4.1339", true, null!);
    private static readonly LdapControl ExtendedDnControl = new("1.2.840.113556.1.4.529", true, [0x30, 0x03, 0x02, 0x01, 0x01]);
    private static readonly LdapControl DaclOnly = new("1.2.840.113556.1.4.801", true, [0x30, 0x03, 0x02, 0x01, 0x04]);
    private static readonly Guid MemberAttribute = new("bf9679c0-0de6-11d0-a285-00aa003049e2");
    private static readonly Guid MembershipProperties = new("bc0ac240-79a9-11d0-9020-00c04fc2d4cf");
    private const string PrimaryCoverageError = "ad.primary-coverage";
    private readonly ConcurrentDictionary<(long Source, long Revision), byte[]> domainSids = new();

    public DirectoryKind Kind => DirectoryKind.AdDs;

    public async Task TestAsync(DirectorySource source, CancellationToken ct)
    {
        using var connection = await ConnectAsync(source, ct);
        var domainSid = await DomainSidAsync(connection, source, ct);
        await foreach (var entry in ListAsync(connection, source.SearchBase!, Accounts, PrincipalFields, [DomainScope], ct))
        {
            _ = ObjectId(entry);
            if (PrimaryGroup(entry, domainSid) is null || Enabled(entry) is null)
                throw new DirectoryFailure("ad.attributes-missing");
            break;
        }
        await foreach (var entry in ListAsync(connection, source.SearchBase!, Groups, GroupFields, [DomainScope, ExtendedDnControl, DaclOnly], ct))
        {
            var id = ObjectId(entry);
            var group = new GroupMembership();
            var next = ReadMemberRange(entry, group, 0, null);
            await ReadRemainingRangesAsync(connection, id, entry.GetStringValueOrDefault("uSNChanged"), group, next, null, ct);
            if (group.Error is not null && Msg.TryDecode(group.Error, out var error)) throw new DirectoryFailure(error!);
            break;
        }
    }

    public async Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        using var connection = await ConnectAsync(source, ct);
        var domainSid = await DomainSidAsync(connection, source, ct);
        var inventory = new DirectoryInventory();
        var primaryGroups = new Dictionary<uint, GroupMembership>();
        var ranges = new List<(string Id, string? Version, int Next)>();
        var membersToResolve = new HashSet<string>(StringComparer.Ordinal);
        var hints = new Dictionary<string, MemberHint>(StringComparer.Ordinal);
        var domainSddl = Sddl(domainSid);

        await foreach (var entry in ListAsync(connection, source.SearchBase!, Groups, GroupFields, [DomainScope, ExtendedDnControl, DaclOnly], ct))
        {
            var id = ObjectId(entry);
            var sid = entry.GetBytesValueOrDefault("objectSid");
            inventory.Observe(new(id, ObjectKind.Group, DisplayName(entry), HasMetadata: true, Sid: IsSid(sid) ? Sddl(sid!) : null));
            if (!inventory.Groups.TryAdd(id, new GroupMembership()))
                throw new DirectoryFailure("ad.duplicate-group");
            var group = inventory.Groups[id];
            if (!IsSid(sid)) group.Incomplete(PrimaryCoverageError);
            else if (InDomain(sid!, domainSid) && !primaryGroups.TryAdd(BinaryPrimitives.ReadUInt32LittleEndian(sid.AsSpan()[^4..]), group))
                throw new DirectoryFailure("ad.duplicate-sid");
            var next = ReadMemberRange(entry, group, 0, hints);
            if (next is { } start) ranges.Add((id, entry.GetStringValueOrDefault("uSNChanged"), start));
        }

        var primaryIncomplete = false;
        await foreach (var entry in ListAsync(connection, source.SearchBase!, Accounts, PrincipalFields, [DomainScope], ct))
        {
            var account = ObservePrincipal(inventory, entry);
            if (account.Kind is not (ObjectKind.User or ObjectKind.Device))
            {
                primaryIncomplete = true;
                continue;
            }
            var rid = PrimaryGroup(entry, domainSid);
            if (rid is null) primaryIncomplete = true;
            else if (primaryGroups.TryGetValue(rid.Value, out var group)) group.Members.Add(account.Id);
        }
        inventory.EnumeratedKinds.UnionWith([ObjectKind.Group, ObjectKind.User, ObjectKind.Device]);
        // AD omits what this account may not read. Someone in a domain has signed in, so no date at all means unreadable.
        inventory.SignInsRead = inventory.Objects.Values.Any(o => o.LastSignInAt is not null);
        if (primaryIncomplete)
            foreach (var group in primaryGroups.Values) group.Incomplete(PrimaryCoverageError);

        foreach (var (id, version, next) in ranges)
            await ReadRemainingRangesAsync(connection, id, version, inventory.Groups[id], next, hints, ct);
        foreach (var group in inventory.Groups.Values)
            foreach (var member in group.Members)
                if (!inventory.Objects.ContainsKey(member)) membersToResolve.Add(member);

        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        LdapConnection? catalog = null;
        var catalogTried = false;
        try
        {
            foreach (var id in membersToResolve)
            {
                try
                {
                    var entry = await ReadObjectAsync(connection, id, PrincipalFields, [], ct);
                    if (entry is not null && ObjectId(entry) == id && entry.GetOrDefault("objectClass") is not null)
                    {
                        ObservePrincipal(inventory, entry);
                        continue;
                    }
                }
                catch (DirectoryFailure) { /* Try the forest below, or preserve the identity and mark the referencing groups. */ }

                // A member from another domain of the forest is identified by its SID. Keep it, typed through the
                // global catalog when reachable; snapshots resolve it through that domain's own source if configured.
                if (hints.TryGetValue(id, out var hint) && hint.Sid is { } sid && IsForeign(sid, domainSddl))
                {
                    if (!catalogTried)
                    {
                        catalogTried = true;
                        catalog = await GlobalCatalogAsync(source, ct);
                    }
                    LdapEntry? found = null;
                    if (catalog is not null)
                    {
                        try { found = await ReadObjectAsync(catalog, id, PrincipalFields, [], ct); }
                        catch (DirectoryFailure) { found = null; }
                    }
                    if (found is not null && ObjectId(found) == id && found.GetOrDefault("objectClass") is not null)
                        ObserveForeign(inventory, found);
                    else
                        inventory.Observe(new(id, ObjectKind.Other, NameFromDn(hint.Dn) ?? sid, HasMetadata: true, Foreign: true));
                    continue;
                }
                unresolved.Add(id);
                inventory.Observe(new(id, ObjectKind.Other, null));
            }
        }
        finally
        {
            catalog?.Dispose();
        }
        if (unresolved.Count != 0)
            foreach (var group in inventory.Groups.Values)
                if (group.Members.Overlaps(unresolved))
                    group.Incomplete("ad.member-types");
        return inventory;
    }

    public async Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(externalId, "D", out var id) || id == Guid.Empty) return new(OwnerStatus.Unverified);
        using var connection = await ConnectAsync(source, ct);
        var key = (source.Id, source.Revision);
        if (!domainSids.TryGetValue(key, out var domainSid))
            domainSids[key] = domainSid = await DomainSidAsync(connection, source, ct);
        var entry = await ReadObjectAsync(connection, id.ToString("D"), PrincipalFields, [], ct);
        if (entry is null) return new(OwnerStatus.Missing);
        if (ObjectId(entry) != id.ToString("D")) return new(OwnerStatus.Unverified);
        var kind = KindOf(entry);
        if (kind == ObjectKind.Other) return new(OwnerStatus.Unverified);
        var sid = entry.GetBytesValueOrDefault("objectSid");
        if (!IsSid(sid)) return new(OwnerStatus.Unverified);
        if (kind != ObjectKind.User || !InDomain(sid!, domainSid)) return new(OwnerStatus.Missing);
        return DirectoryAddress.Owner(Enabled(entry), entry.GetStringValueOrDefault("mail"));
    }

    private Task<LdapConnection> ConnectAsync(DirectorySource source, CancellationToken ct) => ConnectAsync(source, source.Port, ct);

    private async Task<LdapConnection?> GlobalCatalogAsync(DirectorySource source, CancellationToken ct)
    {
        if (!source.UseGlobalCatalog)
            return null;
        try { return await ConnectAsync(source, source.StartTls ? 3268 : 3269, ct); }
        catch (DirectoryFailure) { return null; }
    }

    private async Task<LdapConnection> ConnectAsync(DirectorySource source, int port, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(source.Host) || Uri.CheckHostName(source.Host) == UriHostNameType.Unknown ||
            source.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(source.SearchBase) ||
            string.IsNullOrWhiteSpace(source.BindName) || string.IsNullOrWhiteSpace(source.Secret))
            throw new DirectoryFailure("ad.not-configured");
        string password;
        try { password = secrets.Unprotect(source.Secret); }
        catch (Exception e) when (e is CryptographicException or FormatException)
        { throw new DirectoryFailure("ad.secret-unreadable"); }
        if (string.IsNullOrEmpty(password)) throw new DirectoryFailure("ad.secret-empty");

        return await LdapChannel.OpenAsync(trust, source.Host, port, source.StartTls, source.BindName, password, Failure, "ad.tls-failed", ct);
    }

    private static async Task<byte[]> DomainSidAsync(LdapConnection connection, DirectorySource source, CancellationToken ct)
    {
        var root = await ReadBaseAsync(connection, "", AnyObject, ["defaultNamingContext"], [], ct);
        var namingContext = root?.GetStringValueOrDefault("defaultNamingContext");
        if (string.IsNullOrEmpty(namingContext)) throw new DirectoryFailure("ad.no-naming-context");
        var domain = await ReadBaseAsync(connection, source.SearchBase!, "(objectClass=domainDNS)", ["objectSid"], [], ct);
        var sid = domain?.GetBytesValueOrDefault("objectSid");
        if (domain is null || !string.Equals(domain.Dn, namingContext, StringComparison.OrdinalIgnoreCase) || !IsSid(sid))
            throw new DirectoryFailure("ad.search-base");
        return sid!;
    }

    private static async Task ReadRemainingRangesAsync(LdapConnection connection, string id, string? version,
        GroupMembership group, int? next, Dictionary<string, MemberHint>? hints, CancellationToken ct)
    {
        while (next is { } start)
        {
            try
            {
                var range = MemberRange + start.ToString(CultureInfo.InvariantCulture) + "-*";
                var entry = await ReadBaseAsync(connection, GuidDn(id), Groups, ["objectGUID", "uSNChanged", range], [ExtendedDnControl], ct);
                if (entry is null || ObjectId(entry) != id || string.IsNullOrEmpty(version) ||
                    entry.GetStringValueOrDefault("uSNChanged") != version)
                {
                    group.Incomplete("ad.range-changed");
                    return;
                }
                next = ReadMemberRange(entry, group, start, hints);
            }
            catch (DirectoryFailure error)
            {
                group.Incomplete(Msg.TryDecode(error.Message, out var message) ? message! : new Msg("ad.operation-failed"));
                return;
            }
        }
    }

    internal static int? ReadMemberRange(LdapEntry entry, GroupMembership group, int start, Dictionary<string, MemberHint>? hints)
    {
        LdapAttribute? range = null;
        foreach (var attribute in entry.GetAttributeSet().Values)
            if (attribute.Name.StartsWith(MemberRange, StringComparison.OrdinalIgnoreCase))
            {
                range = attribute;
                break;
            }
        if (range is null)
        {
            var member = entry.GetOrDefault("member");
            if (start == 0 && member is not null && member.Size() > 0) ReadMembers(member, group, hints);
            else if (start != 0 || !CanVerifyEmptyMembership(entry.GetBytesValueOrDefault("nTSecurityDescriptor")))
                group.Incomplete("ad.member-omitted");
            return null;
        }

        var returned = range.Name.AsSpan(MemberRange.Length);
        var dash = returned.IndexOf('-');
        if (dash < 1 || !int.TryParse(returned[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var rangeStart) || rangeStart != start)
        {
            group.Incomplete("ad.range-noncontiguous");
            return null;
        }
        ReadMembers(range, group, hints);
        var end = returned[(dash + 1)..];
        if (end.SequenceEqual("*")) return null;
        if (int.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out var rangeEnd) &&
            rangeEnd >= start && rangeEnd < int.MaxValue && range.Size() == rangeEnd - start + 1)
            return rangeEnd + 1;
        group.Incomplete("ad.range-invalid");
        return null;
    }

    private static void ReadMembers(LdapAttribute attribute, GroupMembership group, Dictionary<string, MemberHint>? hints)
    {
        foreach (var value in attribute.StringValues)
        {
            if (ParseExtendedDn(value) is { } member)
            {
                group.Members.Add(member.Guid);
                hints?.TryAdd(member.Guid, new MemberHint(member.Sid, member.Dn));
            }
            else group.Incomplete("ad.member-guid");
        }
    }

    internal sealed record MemberHint(string? Sid, string? Dn);
    internal sealed record ExtendedDn(string Guid, string? Sid, string? Dn);

    /// <summary>Parses the extended DN form <c>&lt;GUID=...&gt;;&lt;SID=S-1-...&gt;;CN=...</c> returned with control flag 1.</summary>
    internal static ExtendedDn? ParseExtendedDn(string value)
    {
        if (value.IndexOf('>') != 42 || !value.StartsWith("<GUID=", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(value.AsSpan(6, 36), "D", out var guid) || guid == Guid.Empty)
            return null;
        var rest = value.AsSpan(43);
        string? sid = null;
        if (rest.StartsWith(";<SID=", StringComparison.OrdinalIgnoreCase))
        {
            var close = rest.IndexOf('>');
            if (close > 6)
            {
                var candidate = rest[6..close].ToString();
                sid = candidate.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ? candidate.ToUpperInvariant() : null;
                rest = rest[(close + 1)..];
            }
        }
        var dn = rest.StartsWith(";") ? rest[1..].ToString() : null;
        return new ExtendedDn(guid.ToString("D"), sid, string.IsNullOrEmpty(dn) ? null : dn);
    }

    /// <summary>The first RDN value of a DN, unescaped: a readable label for a member this domain cannot describe.</summary>
    internal static string? NameFromDn(string? dn)
    {
        if (string.IsNullOrEmpty(dn)) return null;
        var equals = dn.IndexOf('=');
        if (equals < 1) return null;
        var name = new StringBuilder();
        for (var i = equals + 1; i < dn.Length; i++)
        {
            if (dn[i] == '\\' && i + 1 < dn.Length) { name.Append(dn[++i]); continue; }
            if (dn[i] == ',') break;
            name.Append(dn[i]);
        }
        return name.Length == 0 ? null : name.ToString();
    }

    /// <summary>The SDDL form S-R-I-S-S... of a binary SID.</summary>
    internal static string Sddl(byte[] sid)
    {
        var authority = 0UL;
        for (var i = 2; i < 8; i++) authority = (authority << 8) | sid[i];
        var text = new StringBuilder("S-").Append(sid[0]).Append('-').Append(authority);
        for (var i = 0; i < sid[1]; i++)
            text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(sid.AsSpan(8 + i * 4)));
        return text.ToString();
    }

    /// <summary>True for an account SID outside this domain: not the domain SID plus one RID.</summary>
    internal static bool IsForeign(string sid, string domainSddl) =>
        !(sid.StartsWith(domainSddl + "-", StringComparison.OrdinalIgnoreCase) &&
          sid.AsSpan(domainSddl.Length + 1).IndexOf('-') < 0);

    private static ObservedObject ObservePrincipal(DirectoryInventory inventory, LdapEntry entry)
    {
        var kind = KindOf(entry);
        var principal = new ObservedObject(ObjectId(entry), kind, DisplayName(entry),
            kind == ObjectKind.User ? DirectoryAddress.Parse(entry.GetStringValueOrDefault("mail")) : null,
            kind is ObjectKind.User or ObjectKind.Device ? Enabled(entry) : null, HasMetadata: true,
            Language: kind == ObjectKind.User ? entry.GetStringValueOrDefault("preferredLanguage") : null,
            Login: kind == ObjectKind.User ? entry.GetStringValueOrDefault("sAMAccountName") : null,
            GivenName: kind == ObjectKind.User ? entry.GetStringValueOrDefault("givenName") : null,
            Surname: kind == ObjectKind.User ? entry.GetStringValueOrDefault("sn") : null);
        if (kind == ObjectKind.User)
            principal = principal with
            {
                Sid = entry.GetBytesValueOrDefault("objectSid") is { } sid && IsSid(sid) ? Sddl(sid) : null,
                LastSignInAt = FileTime(entry.GetStringValueOrDefault("lastLogonTimestamp")),
                CreatedAt = GeneralizedTime(entry.GetStringValueOrDefault("whenCreated")),
                ExpiresAt = FileTime(entry.GetStringValueOrDefault("accountExpires"))
            };
        inventory.Observe(principal);
        return principal;
    }

    /// <summary>A Windows file time; 0 and the largest value both mean never.</summary>
    internal static DateTimeOffset? FileTime(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0 &&
        ticks <= DateTimeOffset.MaxValue.ToFileTime() ? DateTimeOffset.FromFileTime(ticks).ToUniversalTime() : null;

    /// <summary>The time AD writes for whenCreated, such as 20240115083012.0Z.</summary>
    internal static DateTimeOffset? GeneralizedTime(string? value) =>
        DateTimeOffset.TryParseExact(value, "yyyyMMddHHmmss'.0Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;

    private static void ObserveForeign(DirectoryInventory inventory, LdapEntry entry)
    {
        var kind = KindOf(entry);
        inventory.Observe(new ObservedObject(ObjectId(entry), kind, DisplayName(entry),
            Enabled: kind is ObjectKind.User or ObjectKind.Device ? Enabled(entry) : null, HasMetadata: true, Foreign: true));
    }

    private static ObjectKind KindOf(LdapEntry entry)
    {
        var classes = entry.GetOrDefault("objectClass");
        if (classes is null) return ObjectKind.Other;
        var account = false;
        foreach (var value in classes.StringValues)
        {
            if (value.Equals("group", StringComparison.OrdinalIgnoreCase)) return ObjectKind.Group;
            if (value.Equals("computer", StringComparison.OrdinalIgnoreCase)) return ObjectKind.Device;
            if (value.Equals("foreignSecurityPrincipal", StringComparison.OrdinalIgnoreCase)) return ObjectKind.ForeignPrincipal;
            account |= value.Equals("user", StringComparison.OrdinalIgnoreCase);
        }
        return account ? ObjectKind.User : ObjectKind.Other;
    }

    private static bool? Enabled(LdapEntry entry) => uint.TryParse(entry.GetStringValueOrDefault("userAccountControl"),
        NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ? (flags & 2) == 0 : null;
    private static string? DisplayName(LdapEntry entry) => entry.GetStringValueOrDefault("displayName") ?? entry.GetStringValueOrDefault("name");
    private static string ObjectId(LdapEntry entry) => entry.GetBytesValueOrDefault("objectGUID") is { Length: 16 } bytes &&
        new Guid(bytes) is var id && id != Guid.Empty ? id.ToString("D") : throw new DirectoryFailure("ad.object-guid");
    private static string GuidDn(string id) => "<GUID=" + id + ">";
    private static uint? PrimaryGroup(LdapEntry entry, byte[] domainSid) =>
        entry.GetBytesValueOrDefault("objectSid") is { } sid && InDomain(sid, domainSid) &&
        uint.TryParse(entry.GetStringValueOrDefault("primaryGroupID"), NumberStyles.None, CultureInfo.InvariantCulture, out var rid) ? rid : null;
    private static bool IsSid(byte[]? sid) => sid is { Length: >= 8 } && sid[0] == 1 && sid.Length == 8 + sid[1] * 4;
    private static bool InDomain(byte[] sid, byte[] domain) => IsSid(sid) && sid.Length == domain.Length + 4 &&
        sid.AsSpan(2, domain.Length - 2).SequenceEqual(domain.AsSpan(2));

    // AD silently omits unreadable attributes. Accept an omitted member as empty only when the
    // DACL establishes Read Property for this authenticated connection without relying on group claims.
    private static bool CanVerifyEmptyMembership(byte[]? descriptor)
    {
        if (descriptor is not { Length: >= 20 } || descriptor[0] != 1) return false;
        var control = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(2));
        if ((control & 0x8004) != 0x8004) return false; // self-relative and DACL present
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(16));
        if (offset == 0) return true; // null DACL grants access
        if (offset < 20 || offset > descriptor.Length - 8) return false;
        var acl = descriptor.AsSpan((int)offset);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(acl[2..]);
        if (size < 8 || size > acl.Length) return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(acl[4..]);
        var entries = acl[8..size];
        for (var i = 0; i < count; i++)
        {
            if (entries.Length < 8) return false;
            var aceSize = BinaryPrimitives.ReadUInt16LittleEndian(entries[2..]);
            if (aceSize < 8 || aceSize > entries.Length) return false;
            var ace = entries[..aceSize];
            entries = entries[aceSize..];
            if ((ace[1] & 8) != 0) continue; // inherit-only
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(ace[4..]);
            if ((mask & 0x90000010) == 0) continue; // GENERIC_READ | GENERIC_ALL | READ_PROPERTY
            var type = ace[0];
            if (type is not (0 or 1 or 5 or 6 or 9 or 10 or 11 or 12)) return false;
            var sidOffset = 8;
            var memberProperty = true;
            if (type is 5 or 6 or 11 or 12)
            {
                if (ace.Length < 12) return false;
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(ace[8..]);
                if ((flags & ~3U) != 0) return false;
                sidOffset = 12;
                if ((flags & 1) != 0)
                {
                    if (ace.Length < sidOffset + 16) return false;
                    var property = new Guid(ace.Slice(sidOffset, 16));
                    memberProperty = property == MemberAttribute || property == MembershipProperties;
                    if (!memberProperty && type is 6 or 12) return false; // an object-type deny can cover child properties
                    sidOffset += 16;
                }
                if ((flags & 2) != 0) sidOffset += 16;
            }
            if (!memberProperty) continue;
            if (ace.Length < sidOffset + 8) return false;
            var trustee = ace[sidOffset..];
            if (type is 1 or 6 or 10 or 12)
            {
                if (!trustee.StartsWith(new byte[] { 1, 1, 0, 0, 0, 0, 0, 5, 7, 0, 0, 0 })) return false; // not anonymous
                continue;
            }
            if (type is 0 or 5 &&
                (trustee.SequenceEqual(new byte[] { 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0 }) ||
                 trustee.SequenceEqual(new byte[] { 1, 1, 0, 0, 0, 0, 0, 5, 11, 0, 0, 0 }))) return true;
        }
        return false;
    }

    private static async Task<LdapEntry?> ReadObjectAsync(LdapConnection connection, string id, string[] fields,
        LdapControl[] controls, CancellationToken ct) => await ReadBaseAsync(connection, GuidDn(id), AnyObject, fields, controls, ct, allowMissing: true);

    private static async Task<LdapEntry?> ReadBaseAsync(LdapConnection connection, string dn, string filter, string[] fields,
        LdapControl[] controls, CancellationToken ct, bool allowMissing = false)
    {
        var queue = await SearchAsync(connection, dn, LdapConnection.ScopeBase, filter, fields, controls, ct);
        LdapEntry? entry = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            switch (Response(queue))
            {
                case LdapSearchResult result when entry is null: entry = result.Entry; break;
                case LdapResponse { ResultCode: LdapException.Success }: return entry;
                case LdapResponse { ResultCode: LdapException.NoSuchObject } when allowMissing && entry is null: return null;
                case LdapResponse end: throw Failure(end.ResultCode);
                case LdapSearchResultReference: throw Failure(LdapException.Referral);
                default: throw new DirectoryFailure("ad.base-incomplete");
            }
        }
    }

    private static async IAsyncEnumerable<LdapEntry> ListAsync(LdapConnection connection, string dn, string filter,
        string[] fields, LdapControl[] controls, [EnumeratorCancellation] CancellationToken ct)
    {
        byte[]? cookie = null;
        do
        {
            var queue = await SearchAsync(connection, dn, LdapConnection.ScopeSub, filter, fields,
                [.. controls, new SimplePagedResultsControl(PageSize, cookie!)], ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var reply = Response(queue);
                if (reply is LdapSearchResult entry) { yield return entry.Entry; continue; }
                if (reply is LdapSearchResultReference) throw Failure(LdapException.Referral);
                if (reply is not LdapResponse end) throw new DirectoryFailure("ad.page-incomplete");
                if (end.ResultCode != LdapException.Success) throw Failure(end.ResultCode);
                cookie = end.Controls?.OfType<SimplePagedResultsControl>().SingleOrDefault()?.Cookie
                    ?? throw new DirectoryFailure("ad.page-unconfirmed");
                break;
            }
        } while (cookie.Length != 0);
    }

    private static async Task<LdapSearchQueue> SearchAsync(LdapConnection connection, string dn, int scope, string filter,
        string[] fields, LdapControl[] controls, CancellationToken ct)
    {
        var constraints = new LdapSearchConstraints { TimeLimit = OperationTimeoutMs, ServerTimeLimit = 9, MaxResults = 0, ReferralFollowing = false };
        if (controls.Length != 0) constraints.SetControls(controls);
        try { return await connection.SearchAsync(dn, scope, filter, fields, false, null!, constraints, ct); }
        catch (LdapException error) { ct.ThrowIfCancellationRequested(); throw Failure(error.ResultCode); }
    }

    private static LdapMessage Response(LdapSearchQueue queue)
    {
        try { return queue.GetResponse(); }
        catch (LdapException error) { throw Failure(error.ResultCode); }
    }

    private static DirectoryFailure Failure(int code) => new(code switch
    {
        LdapException.InvalidCredentials => "ad.bind-rejected",
        LdapException.InsufficientAccessRights => "ad.access-denied",
        LdapException.NoSuchObject => "ad.base-missing",
        LdapException.Referral => "ad.referral",
        LdapException.TimeLimitExceeded or LdapException.LdapTimeout or LdapException.Busy or LdapException.Unavailable => "ad.unavailable",
        LdapException.ServerDown or LdapException.ConnectError => "ad.connection-failed",
        LdapException.UnavailableCriticalExtension => "ad.controls-unsupported",
        _ => "ad.operation-failed"
    });
}
