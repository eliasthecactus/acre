using Acre.Data;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>A present group and how its effective owner was reached.</summary>
public sealed record OwnedGroup(long Id, string Name, string Source, DirectoryKind Kind, long? FolderId, long? FromFolderId, ActiveReview? Review)
{
    public bool Direct => FromFolderId is null;
}

public sealed record ActiveReview(long Id, ReviewState State, bool Overdue);

/// <summary>One owner's share: the groups they own, directly or through a folder, and the folders assigned to them.</summary>
public sealed record OwnerShare(long Id, OwnerChoice? Person, IReadOnlyList<OwnedGroup> Groups, IReadOnlyList<Folder> Folders)
{
    public int Direct => Groups.Count(g => g.Direct);
    public int Inherited => Groups.Count - Direct;
    public int ActiveReviews => Groups.Count(g => g.Review is not null);
    public int Overdue => Groups.Count(g => g.Review?.Overdue == true);
    /// <summary>Resource key of the reason reviews of this owner's groups go to the fallback mailbox, if any.</summary>
    public string? Problem => Person is null ? "owner.problem.missing" : Person.Problem;
    public string Name => Person?.Name ?? "";
}

/// <summary>
/// Everyone who owns a present group or has a folder assigned, computed with the same inheritance as review routing:
/// the group's own owner, otherwise the nearest folder above it with one. Reads cached directory data only.
/// </summary>
public sealed class OwnerIndex
{
    private OwnerIndex(IReadOnlyList<OwnerShare> owners, int unowned)
    {
        Owners = owners;
        Unowned = unowned;
    }

    public IReadOnlyList<OwnerShare> Owners { get; }
    public int Unowned { get; }

    public OwnerShare? Find(long id) => Owners.FirstOrDefault(o => o.Id == id);

    internal static async Task<OwnerIndex> LoadAsync(AcreDb db, CancellationToken ct)
    {
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var reviews = (await db.Reviews.AsNoTracking().Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .Select(r => new { r.GroupId, r.Id, r.State, r.Overdue }).ToArrayAsync(ct))
            .ToDictionary(r => r.GroupId, r => new ActiveReview(r.Id, r.State, r.Overdue));
        var groups = await AdminQueries.Groups(db).Where(g => !g.Group.Missing && !g.Group.Foreign)
            .OrderBy(g => g.Group.Name).ThenBy(g => g.Group.Id)
            .Select(g => new
            {
                g.Group.Id, g.Group.Name, Source = g.Source.Name, g.Source.Kind,
                OwnerId = g.Setting == null ? null : g.Setting.OwnerId,
                FolderId = g.Setting == null ? null : g.Setting.FolderId
            }).ToArrayAsync(ct);

        var owned = new Dictionary<long, List<OwnedGroup>>();
        var unowned = 0;
        foreach (var group in groups)
        {
            var (owner, fromFolder) = EffectiveOwner.Resolve(folders, group.OwnerId, group.FolderId);
            if (owner is not { } id)
            {
                ++unowned;
                continue;
            }
            if (!owned.TryGetValue(id, out var list))
                owned[id] = list = [];
            list.Add(new OwnedGroup(group.Id, group.Name, group.Source, group.Kind, group.FolderId, fromFolder, reviews.GetValueOrDefault(group.Id)));
        }

        var assigned = folders.Values.Where(f => f.OwnerId is not null).OrderBy(f => f.Name).ThenBy(f => f.Id).ToLookup(f => f.OwnerId!.Value);
        var ids = owned.Keys.Concat(assigned.Select(a => a.Key)).Distinct().ToArray();
        var people = ids.Length == 0 ? new Dictionary<long, OwnerChoice>()
            : await Organization.People(db).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var owners = ids
            .Select(id => new OwnerShare(id, people.GetValueOrDefault(id), owned.GetValueOrDefault(id) ?? [], assigned[id].ToArray()))
            .OrderBy(o => o.Person is null).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id)
            .ToArray();
        return new OwnerIndex(owners, unowned);
    }
}
