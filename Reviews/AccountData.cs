using System.Buffers.Binary;
using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>What the owner sees about a reviewed account, as of <see cref="CapturedGraph.At"/>. Its groups are in <see cref="SnapshotData.Groups"/>.</summary>
/// <param name="LastSignInAt">For an AD account, a later sign-in to its Entra copy counts.</param>
/// <param name="SignInsRead">Whether the source gives sign-in dates; without them, a missing date means nothing.</param>
/// <param name="Matched">For an application account: whether Acre looked for its directory account. <paramref name="Person"/> is then the match, or null for none.</param>
public sealed record SnapshotAccount(DirectoryKind SourceKind, string? Login, string? Address, bool? Enabled, DateTimeOffset? LastSignInAt,
    bool SignInsRead, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, bool Matched = false, SnapshotPerson? Person = null);

/// <summary>A set of reviewed accounts with the groups they are direct members of, loaded once for a batch.</summary>
internal sealed class AccountData
{
    private sealed record Entry(DirectoryObject Account, DirectorySource Source, DateTimeOffset? LastSignInAt, bool Matched, DirectoryPerson? Person);

    private readonly Dictionary<long, Entry> accounts;
    private readonly ILookup<long, SnapshotMember> groups;

    private AccountData(Dictionary<long, Entry> accounts, ILookup<long, SnapshotMember> groups) => (this.accounts, this.groups) = (accounts, groups);

    internal static async Task<AccountData> LoadAsync(AcreDb db, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return new AccountData([], Array.Empty<SnapshotMember>().ToLookup(_ => 0L));
        var rows = await (from account in db.Objects.AsNoTracking()
                          join source in db.Sources.AsNoTracking() on account.SourceId equals source.Id
                          where ids.Contains(account.Id) && account.Kind == ObjectKind.User
                          select new { Account = account, Source = source }).ToArrayAsync(ct);
        var people = await PersonMatch.FindAsync(db, rows.Where(r => PersonMatch.Applies(r.Source.Kind))
            .Select(r => new PersonMatch.Account(r.Account.Id, r.Account.Address, r.Account.Login)).ToArray(), ct);
        var copies = await AccountLinks.SignIns(db).Where(s => ids.Contains(s.OriginalId)).GroupBy(s => s.OriginalId)
            .Select(g => new { g.Key, At = g.Max(s => s.At) }).ToDictionaryAsync(g => g.Key, g => g.At, ct);
        // Groups of another AD domain know the account as a foreign object with the same GUID.
        var elsewhere = await (from account in db.Objects.AsNoTracking()
                               join foreign in db.Objects.AsNoTracking() on account.ExternalId equals foreign.ExternalId
                               where ids.Contains(account.Id) && foreign.Foreign && foreign.SourceId != account.SourceId
                               select new { MemberId = foreign.Id, account.Id }).ToArrayAsync(ct);
        var members = rows.Select(r => (MemberId: r.Account.Id, r.Account.Id)).Concat(elsewhere.Select(e => (e.MemberId, e.Id))).ToLookup(m => m.MemberId, m => m.Id);
        var memberIds = members.Select(m => m.Key).ToArray();
        var memberships = await (from edge in db.Edges.AsNoTracking()
                                 join item in db.Objects.AsNoTracking() on edge.GroupId equals item.Id
                                 join source in db.Sources.AsNoTracking() on item.SourceId equals source.Id
                                 where memberIds.Contains(edge.MemberId) && !item.Missing && source.Enabled
                                 select new { edge.MemberId, item.Id, item.SourceId, SourceName = source.Name, item.ExternalId, item.Kind, item.Name }).ToArrayAsync(ct);
        return new AccountData(
            rows.ToDictionary(r => r.Account.Id, r => new Entry(r.Account, r.Source, Later(r.Account.LastSignInAt, copies.GetValueOrDefault(r.Account.Id)),
                people.TryGetValue(r.Account.Id, out var person), person)),
            memberships.SelectMany(m => members[m.MemberId].Select(id => (Account: id,
                Group: new SnapshotMember(m.Id, m.SourceId, m.SourceName, m.ExternalId, m.Kind, m.Name, null, false))))
                .Distinct().ToLookup(m => m.Account, m => m.Group));
    }

    private static DateTimeOffset? Later(DateTimeOffset? one, DateTimeOffset? other) => one is null || other > one ? other : one;

    /// <summary>One of the accounts this was loaded for, as a review shows it.</summary>
    internal (CapturedGraph? Graph, Msg? Blocker) Read(long id, DateTimeOffset now, int snapshotHours)
    {
        var (account, source, lastSignInAt, matched, person) = accounts[id];
        if (source.LastSuccessAt is not { } observed)
            return (null, new Msg("snapshot.account-incomplete"));
        if (observed < now.AddHours(-snapshotHours))
            return (null, new Msg("snapshot.account-stale"));
        var data = Describe(id);
        return (new CapturedGraph(observed, Fingerprint(account, lastSignInAt, data.Groups, matched, person), data), null);
    }

    /// <summary>The account as last synchronized, however old that is.</summary>
    internal SnapshotData Describe(long id)
    {
        var (account, source, lastSignInAt, matched, person) = accounts[id];
        return new SnapshotData(account.Name, source.Name, [], [], groups[id].OrderBy(g => g.Id).ToArray(), [], new SnapshotAccount(source.Kind, account.Login, account.Address,
            account.Enabled, lastSignInAt, source.SignInsReadAt is not null, account.AccountCreatedAt, account.AccountExpiresAt,
            matched, person is null ? null : new SnapshotPerson(person.Name, person.SourceName, person.Enabled)));
    }

    /// <summary>
    /// What makes a new version. The date of the last sign-in is left out, only whether there is one: it changes daily for an
    /// account in use, and every new version discards a decision that is just being made.
    /// </summary>
    private static string Fingerprint(DirectoryObject account, DateTimeOffset? lastSignInAt, SnapshotMember[] groups, bool matched, DirectoryPerson? person)
    {
        static byte State(bool? enabled) => enabled == true ? (byte)1 : enabled == false ? (byte)2 : (byte)0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[21];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, account.Id);
        buffer[8] = State(account.Enabled);
        buffer[9] = lastSignInAt is null ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteInt64LittleEndian(buffer[10..], account.AccountExpiresAt?.UtcTicks ?? 0);
        buffer[18] = !matched ? (byte)0 : person is null ? (byte)1 : (byte)2;
        buffer[19] = State(person?.Enabled);
        buffer[20] = 0;
        hash.AppendData(buffer);
        foreach (var group in groups)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer, group.Id);
            hash.AppendData(buffer[..8]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
