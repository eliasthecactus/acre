using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <param name="Matched">For an application account: whether Acre looked for its directory account. <paramref name="Person"/> is then the match, or null for none.</param>
public sealed record SnapshotMember(long Id, long SourceId, string SourceName, string ExternalId,
    ObjectKind Kind, string Name, bool? Enabled, bool Missing, bool Foreign = false, bool Matched = false, SnapshotPerson? Person = null);

/// <summary>The AD or Entra account an application account belongs to, as found when the snapshot was taken.</summary>
public sealed record SnapshotPerson(string Name, string SourceName, bool? Enabled);

public sealed record SnapshotEdge(long GroupId, long MemberId);

/// <param name="Account">Set for the review of an account: <paramref name="Groups"/> are then the groups it is a direct member of, and it has no members.</param>
public sealed record SnapshotData(string GroupName, string SourceName, SnapshotMember[] Direct,
    SnapshotMember[] Effective, SnapshotMember[] Groups, SnapshotEdge[] Edges, SnapshotAccount? Account = null)
{
    public static SnapshotData Read(string json) => JsonSerializer.Deserialize<SnapshotData>(json)
        ?? throw new InvalidOperationException("The saved review snapshot is unavailable.");
}

internal sealed record CapturedGraph(DateTimeOffset At, string Fingerprint, SnapshotData Data);

internal static class SnapshotCapture
{
    /// <summary>
    /// Reads the reviewed group's effective membership. A member from another domain of the forest is followed
    /// through the enabled source that imports that domain (matched by object GUID); without one, a foreign group or
    /// a foreign object of unknown type blocks the review, because its members cannot be shown.
    /// </summary>
    internal static async Task<(CapturedGraph? Graph, Msg? Blocker)> ReadAsync(AcreDb db, long groupId,
        DateTimeOffset now, int snapshotHours, CancellationToken ct) =>
        (await MembershipGraph.LoadAsync(db, [groupId], ct)).Read(groupId, now, snapshotHours);
}

/// <summary>
/// Everything reachable from a set of reviewed groups, loaded once: groups often share nested groups and accounts, so a
/// batch of reviews reads each of them a single time. <see cref="Read"/> then follows one group in memory.
/// </summary>
internal sealed class MembershipGraph
{
    private sealed record Node(SnapshotMember Member, bool SourceEnabled, bool SourceSynced, bool CoverageComplete, DateTimeOffset? MembershipAt);

    private readonly Dictionary<long, Node> nodes;
    private readonly ILookup<long, long> members;
    // A foreign group, or a foreign object of unknown type, and the objects of other AD sources it stands for.
    private readonly ILookup<long, long> aliases;

    private MembershipGraph(Dictionary<long, Node> nodes, ILookup<long, long> members, ILookup<long, long> aliases) =>
        (this.nodes, this.members, this.aliases) = (nodes, members, aliases);

    internal static async Task<MembershipGraph> LoadAsync(AcreDb db, long[] groupIds, CancellationToken ct)
    {
        // UNION, rather than UNION ALL, terminates cycles and only visits each reachable object once.
        var ids = await db.Database.SqlQuery<long>($"""
            WITH RECURSIVE links("GroupId", "MemberId") AS (
                SELECT e."GroupId", e."MemberId" FROM "Edges" e
                UNION ALL
                SELECT f."Id", a."Id" FROM "Objects" f
                JOIN "Objects" a ON a."ExternalId" = f."ExternalId" AND a."SourceId" <> f."SourceId"
                    AND NOT a."Foreign" AND NOT a."Missing"
                JOIN "Sources" s ON s."Id" = a."SourceId" AND s."Enabled" AND s."Kind" = {(int)DirectoryKind.AdDs}
                WHERE f."Foreign" AND f."Kind" IN ({(int)ObjectKind.Group}, {(int)ObjectKind.Other})
            ), reachable("Value") AS (
                SELECT unnest({groupIds}::bigint[])
                UNION
                SELECT l."MemberId" FROM reachable r JOIN links l ON l."GroupId" = r."Value"
            ) SELECT "Value" FROM reachable
            """).ToArrayAsync(ct);
        var objects = await (from obj in db.Objects.AsNoTracking()
                             join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                             where ids.Contains(obj.Id)
                             select new
                             {
                                 obj.Id, obj.SourceId, obj.ExternalId, obj.Kind, obj.Name, obj.Enabled, obj.Missing, obj.Foreign,
                                 obj.CoverageComplete, obj.MembershipAt, obj.Address, obj.Login,
                                 SourceName = source.Name, SourceEnabled = source.Enabled,
                                 SourceSynced = source.LastSuccessAt != null, SourceKind = source.Kind
                             }).ToArrayAsync(ct);
        // Application accounts are shown with the directory account they belong to, or flagged when there is none.
        var people = await PersonMatch.FindAsync(db, objects.Where(o => PersonMatch.Applies(o.SourceKind) && o.Kind == ObjectKind.User)
            .Select(o => new PersonMatch.Account(o.Id, o.Address, o.Login)).ToArray(), ct);
        var nodes = objects.ToDictionary(o => o.Id, o =>
        {
            var matched = people.TryGetValue(o.Id, out var person);
            return new Node(new SnapshotMember(o.Id, o.SourceId, o.SourceName, o.ExternalId, o.Kind, o.Name, o.Enabled, o.Missing, o.Foreign,
                matched, person is null ? null : new SnapshotPerson(person.Name, person.SourceName, person.Enabled)),
                o.SourceEnabled, o.SourceSynced, o.CoverageComplete, o.MembershipAt);
        });
        var members = (await db.Edges.AsNoTracking().Where(e => ids.Contains(e.GroupId))
            .Select(e => new { e.GroupId, e.MemberId }).ToArrayAsync(ct)).ToLookup(e => e.GroupId, e => e.MemberId);
        // The same condition as in the query above, which has already loaded both ends.
        var aliases = (from foreign in objects
                       where foreign.Foreign && foreign.Kind is (ObjectKind.Group or ObjectKind.Other)
                       join target in objects.Where(o => !o.Foreign && !o.Missing && o.SourceEnabled && o.SourceKind == DirectoryKind.AdDs)
                           on foreign.ExternalId equals target.ExternalId
                       where target.SourceId != foreign.SourceId
                       select (foreign.Id, Target: target.Id)).ToLookup(a => a.Id, a => a.Target);
        return new MembershipGraph(nodes, members, aliases);
    }

    /// <summary>One of the groups this graph was loaded for, as a review shows it.</summary>
    internal (CapturedGraph? Graph, Msg? Blocker) Read(long groupId, DateTimeOffset now, int snapshotHours)
    {
        var objects = Reachable(groupId);
        var resolved = objects.Where(o => !o.Member.Foreign && o.SourceEnabled)
            .GroupBy(o => o.Member.ExternalId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => o.Member).ToArray(), StringComparer.Ordinal);
        var groups = new List<SnapshotMember>();
        var effective = new List<SnapshotMember>();
        var stands = new List<SnapshotEdge>();
        var capturedAt = now;
        var cutoff = now.AddHours(-snapshotHours);
        foreach (var node in objects)
        {
            var member = node.Member;
            if (member.Foreign && member.Kind is ObjectKind.Group or ObjectKind.Other)
            {
                var target = resolved.TryGetValue(member.ExternalId, out var candidates)
                    ? candidates.FirstOrDefault(c => c.SourceId != member.SourceId) : null;
                if (target is null)
                    return (null, new Msg("snapshot.foreign-unresolved", member.Name));
                // Shown as a member; its own membership is the resolved object's.
                stands.Add(new SnapshotEdge(member.Id, target.Id));
                if (member.Kind == ObjectKind.Group)
                    groups.Add(member);
                continue;
            }
            if (member.Kind != ObjectKind.Group)
            {
                effective.Add(member);
                continue;
            }

            if (!node.SourceEnabled || !node.SourceSynced || member.Missing || !node.CoverageComplete ||
                node.MembershipAt is not { } observed)
                return (null, new Msg(member.Id == groupId ? "snapshot.root-incomplete" : "snapshot.nested-incomplete"));
            if (observed < cutoff)
                return (null, new Msg(member.Id == groupId ? "snapshot.root-stale" : "snapshot.nested-stale"));
            if (observed < capturedAt)
                capturedAt = observed;
            groups.Add(member);
        }

        var edges = groups.Where(g => !g.Foreign).SelectMany(g => members[g.Id].Select(m => new SnapshotEdge(g.Id, m))).Concat(stands)
            .OrderBy(e => e.GroupId).ThenBy(e => e.MemberId).ToArray();
        // The same person can be reached directly and through a resolved foreign object: list them once.
        var accounts = effective.Where(m => !(m.Foreign && resolved.ContainsKey(m.ExternalId))).ToArray();
        var direct = edges.Where(e => e.GroupId == groupId).Select(e => nodes[e.MemberId].Member).ToArray();
        var root = nodes[groupId].Member;
        var data = new SnapshotData(root.Name, root.SourceName, direct, accounts, groups.ToArray(), edges);
        return (new CapturedGraph(capturedAt, Fingerprint(groupId, objects.Select(o => o.Member), edges), data), null);
    }

    /// <summary>The group and everything below it, by ascending id: fingerprints depend on this order.</summary>
    private Node[] Reachable(long groupId)
    {
        var seen = new HashSet<long> { groupId };
        var open = new Stack<long>(seen);
        while (open.TryPop(out var id))
        {
            foreach (var next in members[id])
                if (seen.Add(next))
                    open.Push(next);
            foreach (var next in aliases[id])
                if (seen.Add(next))
                    open.Push(next);
        }
        return seen.Order().Select(id => nodes[id]).ToArray();
    }

    private static string Fingerprint(long groupId, IEnumerable<SnapshotMember> members, SnapshotEdge[] edges)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[17];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, groupId);
        hash.AppendData(buffer[..8]);
        // Rows arrive in ascending persisted ID order. Names and timestamps don't change membership.
        foreach (var member in members)
        {
            buffer[0] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], member.Id);
            buffer[9] = (byte)member.Kind;
            buffer[10] = member.Enabled == true ? (byte)1 : member.Enabled == false ? (byte)2 : (byte)0;
            buffer[11] = (byte)((member.Missing ? 1 : 0) | (member.Foreign ? 2 : 0));
            hash.AppendData(buffer[..12]);
            // Only application accounts carry a match, so directory snapshots keep the fingerprint they always had.
            if (member.Matched)
            {
                buffer[0] = 2;
                buffer[1] = member.Person is null ? (byte)0 : member.Person.Enabled == true ? (byte)1 : member.Person.Enabled == false ? (byte)2 : (byte)3;
                hash.AppendData(buffer[..2]);
            }
        }
        foreach (var edge in edges)
        {
            buffer[0] = 1;
            BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], edge.GroupId);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[9..], edge.MemberId);
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
