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
/// <param name="Accounts">Reviewed accounts that belong to this owner, directly or through a folder.</param>
/// <param name="AccountReviews">Active reviews of accounts that go to this person.</param>
/// <param name="DirectAccounts">Accounts assigned to this owner directly, reviewed at the moment or not.</param>
public sealed record OwnerShare(long Id, OwnerChoice? Person, IReadOnlyList<OwnedGroup> Groups, IReadOnlyList<Folder> Folders,
    int Accounts = 0, int AccountReviews = 0, int AccountsOverdue = 0, int DirectAccounts = 0)
{
    public int Direct => Groups.Count(g => g.Direct);
    public int Inherited => Groups.Count - Direct;
    public int ActiveReviews => Groups.Count(g => g.Review is not null) + AccountReviews;
    public int Overdue => Groups.Count(g => g.Review?.Overdue == true) + AccountsOverdue;
    /// <summary>Resource key of the reason reviews of this owner's groups go to the fallback mailbox, if any.</summary>
    public string? Problem => Person is null ? "owner.problem.missing" : Person.Problem;
    public string Name => Person?.Name ?? "";
}

/// <summary>
/// Everyone who owns a present group or an account, or has a folder assigned, computed with the same inheritance as review routing:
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
                Copy = g.LinkedToId != null, OwnerId = g.Setting == null ? null : g.Setting.OwnerId,
                FolderId = g.Setting == null ? null : g.Setting.FolderId
            }).ToArrayAsync(ct);

        var owned = new Dictionary<long, List<OwnedGroup>>();
        var unowned = 0;
        foreach (var group in groups)
        {
            var (owner, fromFolder) = EffectiveOwner.Resolve(folders, group.OwnerId, group.FolderId);
            if (owner is not { } id)
            {
                // A copy needs no owner: the review of its AD group covers it.
                if (!group.Copy && FolderInheritance.Ignoring(folders, group.FolderId) is null)
                    ++unowned;
                continue;
            }
            if (!owned.TryGetValue(id, out var list))
                owned[id] = list = [];
            list.Add(new OwnedGroup(group.Id, group.Name, group.Source, group.Kind, group.FolderId, fromFolder, reviews.GetValueOrDefault(group.Id)));
        }

        // Accounts are only counted: there can be a great many.
        var ignored = folders.Keys.Where(id => FolderInheritance.Ignoring(folders, id) is not null).ToArray();
        var accounts = (await AdminQueries.ReviewedAccounts(db, ignored).Where(a => a.Setting != null && (a.Setting.OwnerId != null || a.Setting.FolderId != null))
            .GroupBy(a => new { a.Setting!.OwnerId, a.Setting.FolderId }).Select(g => new { g.Key.OwnerId, g.Key.FolderId, Count = g.Count() }).ToArrayAsync(ct))
            .Select(a => (Owner: EffectiveOwner.Of(folders, a.OwnerId, a.FolderId), a.Count)).Where(a => a.Owner is not null)
            .GroupBy(a => a.Owner!.Value).ToDictionary(g => g.Key, g => g.Sum(a => a.Count));
        var directAccounts = await db.GroupSettings.AsNoTracking()
            .Where(s => s.OwnerId != null && db.Objects.Any(o => o.Id == s.GroupId && o.Kind == ObjectKind.User && !o.Missing))
            .GroupBy(s => s.OwnerId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var accountReviews = await db.Reviews.AsNoTracking()
            .Where(r => (r.State == ReviewState.Open || r.State == ReviewState.Blocked) && r.RoutedOwnerId != null &&
                db.Objects.Any(o => o.Id == r.GroupId && o.Kind == ObjectKind.User))
            .GroupBy(r => r.RoutedOwnerId!.Value).Select(g => new { g.Key, Count = g.Count(), Overdue = g.Count(r => r.Overdue) })
            .ToDictionaryAsync(g => g.Key, ct);

        var assigned = folders.Values.Where(f => f.OwnerId is not null).OrderBy(f => f.Name).ThenBy(f => f.Id).ToLookup(f => f.OwnerId!.Value);
        var ids = owned.Keys.Concat(accounts.Keys).Concat(directAccounts.Keys).Concat(assigned.Select(a => a.Key)).Distinct().ToArray();
        var people = ids.Length == 0 ? new Dictionary<long, OwnerChoice>()
            : await Organization.People(db).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var owners = ids
            .Select(id => new OwnerShare(id, people.GetValueOrDefault(id), owned.GetValueOrDefault(id) ?? [], assigned[id].ToArray(),
                accounts.GetValueOrDefault(id), accountReviews.GetValueOrDefault(id)?.Count ?? 0, accountReviews.GetValueOrDefault(id)?.Overdue ?? 0,
                directAccounts.GetValueOrDefault(id)))
            .OrderBy(o => o.Person is null).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id)
            .ToArray();
        return new OwnerIndex(owners, unowned);
    }
}
