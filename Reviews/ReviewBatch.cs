using Acre.Data;
using Acre.Directory;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// Batches: checking a review needs its group, folders, members, owner, packet and alerts. For thousands of open reviews
/// they are read for a whole batch at once. The checks are the same with and without a batch; only the reading differs.
/// </summary>
public sealed partial class ReviewService
{
    /// <summary>Reviews checked in one transaction. Small enough that owners who are deciding never wait long for the write lock.</summary>
    internal const int BatchSize = 200;

    // Set while a batch runs. Valid only inside the transaction that loaded it: the write lock keeps the data current.
    private ReviewBatch? batch;

    private sealed class ReviewBatch(ReviewService service, HashSet<long> groupIds, Dictionary<long, GroupContext> groups, OwnerFacts owners,
        MembershipGraph memberships, AccountData accounts, Dictionary<long, (int Version, string Fingerprint)> fingerprints, HashSet<long> uninvited, IDisposable alerts) : IDisposable
    {
        public Dictionary<long, GroupContext> Groups => groups;
        public OwnerFacts Owners => owners;
        public MembershipGraph Memberships => memberships;
        public AccountData Accounts => accounts;

        /// <summary>Whether the batch was loaded for this group. It may still be unknown, and then has no entry in <see cref="Groups"/>.</summary>
        public bool Covers(long groupId) => groupIds.Contains(groupId);

        /// <summary>The review is known to have no invitation from a release before packets that could expire.</summary>
        public bool Uninvited(long reviewId) => uninvited.Contains(reviewId);

        public string? Fingerprint(Review review) =>
            fingerprints.TryGetValue(review.Id, out var stored) && stored.Version == review.Version ? stored.Fingerprint : null;

        public void Dispose()
        {
            service.batch = null;
            alerts.Dispose();
        }
    }

    private async Task<IDisposable> BatchReviewsAsync(long[] reviewIds, CancellationToken ct) =>
        await BatchAsync(await db.Reviews.AsNoTracking().Where(r => reviewIds.Contains(r.Id)).Select(r => r.GroupId).Distinct().ToArrayAsync(ct), ct);

    /// <summary>
    /// Reads what checking the active reviews of these groups needs. Call with the write lock held, before anything is
    /// changed, and dispose the result before the transaction ends.
    /// </summary>
    private async Task<IDisposable> BatchAsync(long[] groupIds, CancellationToken ct)
    {
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        // Tracked, so the checks find and change these very objects.
        var settings = await db.GroupSettings.Where(g => groupIds.Contains(g.GroupId)).ToDictionaryAsync(g => g.GroupId, ct);
        var reviews = await db.Reviews.Where(r => groupIds.Contains(r.GroupId) && (r.State == ReviewState.Open || r.State == ReviewState.Blocked))
            .ToArrayAsync(ct);
        var packetIds = reviews.Select(r => r.PacketId).OfType<long>().Distinct().ToArray();
        await db.Packets.Where(p => packetIds.Contains(p.Id)).LoadAsync(ct);

        var self = await AccountLinks.SelfAsync(db, groupIds, ct);
        var linked = (await GroupLinks.Query(db).Concat(AccountLinks.Query(db)).Where(l => groupIds.Contains(l.CopyId)).Select(l => l.CopyId).ToArrayAsync(ct)).ToHashSet();
        var groups = (await (from obj in db.Objects.AsNoTracking()
                             join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                             where groupIds.Contains(obj.Id) && (obj.Kind == ObjectKind.Group || obj.Kind == ObjectKind.User)
                             select new { obj.Id, obj.Kind, obj.Enabled, Missing = obj.Missing || obj.Foreign, SourceEnabled = source.Enabled }).ToArrayAsync(ct))
            .ToDictionary(g => g.Id, g =>
            {
                var setting = settings.GetValueOrDefault(g.Id);
                return new GroupContext(g.Id, g.Kind, g.Missing, g.SourceEnabled, linked.Contains(g.Id),
                    FolderInheritance.Ignoring(folders, setting?.FolderId) is not null, g.Enabled == false, setting, self.GetValueOrDefault(g.Id));
            });

        var reviewIds = reviews.Select(r => r.Id).ToArray();
        var fingerprints = (await (from snapshot in db.Snapshots.AsNoTracking()
                                   join review in db.Reviews.AsNoTracking() on new { snapshot.ReviewId, snapshot.Version } equals new { ReviewId = review.Id, review.Version }
                                   where reviewIds.Contains(review.Id)
                                   select new { snapshot.ReviewId, snapshot.Version, snapshot.Fingerprint }).ToArrayAsync(ct))
            .ToDictionary(s => s.ReviewId, s => (s.Version, s.Fingerprint));
        var uninvited = reviewIds.ToHashSet();
        uninvited.ExceptWith(await db.Invitations.AsNoTracking().Where(i => reviewIds.Contains(i.ReviewId) && i.RevokedAt == null)
            .Select(i => i.ReviewId).ToArrayAsync(ct));

        var owners = await ownership.FactsAsync(folders, settings.Values, self, ct);
        var memberships = await MembershipGraph.LoadAsync(db, groupIds.Where(id => !self.ContainsKey(id)).ToArray(), ct);
        var accounts = await AccountData.LoadAsync(db, [.. self.Keys], ct);
        var keys = reviewIds.SelectMany(id => AlertConditions.Select(c => AlertKey(id, c))).Concat(groupIds.Select(OwnershipMonitor.Key)).ToArray();
        return batch = new ReviewBatch(this, groupIds.ToHashSet(), groups, owners, memberships, accounts, fingerprints, uninvited, await alerts.PreloadAsync(keys, ct));
    }
}
