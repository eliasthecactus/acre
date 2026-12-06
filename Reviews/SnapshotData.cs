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

public sealed record SnapshotData(string GroupName, string SourceName, SnapshotMember[] Direct,
    SnapshotMember[] Effective, SnapshotMember[] Groups, SnapshotEdge[] Edges)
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
        DateTimeOffset now, int snapshotHours, CancellationToken ct)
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
                SELECT {groupId}::bigint
                UNION
                SELECT l."MemberId" FROM reachable r JOIN links l ON l."GroupId" = r."Value"
            ) SELECT "Value" FROM reachable
            """).ToArrayAsync(ct);
        var objects = await (from obj in db.Objects.AsNoTracking()
                             join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                             where ids.Contains(obj.Id)
                             orderby obj.Id
                             select new
                             {
                                 Object = obj, SourceName = source.Name, SourceEnabled = source.Enabled,
                                 SourceSynced = source.LastSuccessAt != null, SourceKind = source.Kind
                             }).ToArrayAsync(ct);
        // Application accounts are shown with the directory account they belong to, or flagged when there is none.
        var people = await PersonMatch.FindAsync(db, objects.Where(o => PersonMatch.Applies(o.SourceKind) && o.Object.Kind == ObjectKind.User)
            .Select(o => new PersonMatch.Account(o.Object.Id, o.Object.Address, o.Object.Login)).ToArray(), ct);
        var resolved = objects.Where(o => !o.Object.Foreign && o.SourceEnabled)
            .GroupBy(o => o.Object.ExternalId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => o.Object).ToArray(), StringComparer.Ordinal);
        var groups = new List<SnapshotMember>();
        var effective = new List<SnapshotMember>();
        var aliases = new List<SnapshotEdge>();
        var members = new Dictionary<long, SnapshotMember>(objects.Length);
        var capturedAt = now;
        var cutoff = now.AddHours(-snapshotHours);
        foreach (var row in objects)
        {
            var obj = row.Object;
            var matched = people.TryGetValue(obj.Id, out var person);
            var member = new SnapshotMember(obj.Id, obj.SourceId, row.SourceName, obj.ExternalId,
                obj.Kind, obj.Name, obj.Enabled, obj.Missing, obj.Foreign, matched,
                person is null ? null : new SnapshotPerson(person.Name, person.SourceName, person.Enabled));
            members.Add(obj.Id, member);
            if (obj.Foreign && obj.Kind is ObjectKind.Group or ObjectKind.Other)
            {
                var target = resolved.TryGetValue(obj.ExternalId, out var candidates)
                    ? candidates.FirstOrDefault(c => c.SourceId != obj.SourceId) : null;
                if (target is null)
                    return (null, new Msg("snapshot.foreign-unresolved", obj.Name));
                // Shown as a member; its own membership is the resolved object's.
                aliases.Add(new SnapshotEdge(obj.Id, target.Id));
                if (obj.Kind == ObjectKind.Group)
                    groups.Add(member);
                continue;
            }
            if (obj.Kind != ObjectKind.Group)
            {
                effective.Add(member);
                continue;
            }

            if (!row.SourceEnabled || !row.SourceSynced || obj.Missing || !obj.CoverageComplete ||
                obj.MembershipAt is not { } observed)
                return (null, new Msg(obj.Id == groupId ? "snapshot.root-incomplete" : "snapshot.nested-incomplete"));
            if (observed < cutoff)
                return (null, new Msg(obj.Id == groupId ? "snapshot.root-stale" : "snapshot.nested-stale"));
            if (observed < capturedAt)
                capturedAt = observed;
            groups.Add(member);
        }

        var groupIds = groups.Where(g => !g.Foreign).Select(g => g.Id).ToArray();
        var stored = await db.Edges.AsNoTracking().Where(e => groupIds.Contains(e.GroupId))
            .Select(e => new SnapshotEdge(e.GroupId, e.MemberId)).ToArrayAsync(ct);
        var edges = stored.Concat(aliases).Where(e => members.ContainsKey(e.MemberId))
            .OrderBy(e => e.GroupId).ThenBy(e => e.MemberId).ToArray();
        // The same person can be reached directly and through a resolved foreign object: list them once.
        var accounts = effective.Where(m => !(m.Foreign && resolved.ContainsKey(m.ExternalId))).ToArray();
        var direct = edges.Where(e => e.GroupId == groupId).Select(e => members[e.MemberId]).ToArray();
        var root = members[groupId];
        var data = new SnapshotData(root.Name, root.SourceName, direct, accounts, groups.ToArray(), edges);
        return (new CapturedGraph(capturedAt, Fingerprint(groupId, members.Values, edges), data), null);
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
