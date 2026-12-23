using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// A browser session for one packet. <see cref="CredentialId"/> is a packet link id, or the negated id of an invitation
/// from a release before packets, which still opens the packet its review moved into.
/// </summary>
internal readonly record struct ReviewCredential(long PacketId, long CredentialId);

internal enum PortalStatus { Invalid, Fallback, Ready, Done }

/// <summary>One group or account in the owner portal; a group with what changed since its last approved review.</summary>
internal sealed record PortalItem(long ReviewId, int Version, string GroupName, string SourceName, ReviewState State,
    int Direct, int Effective, int? Added, int? Removed, SnapshotMember[] Preview, DateTimeOffset? Deadline,
    string? Description = null, DateTimeOffset? ChangesFrom = null, string? Scope = null,
    SnapshotAccount? Account = null, int MemberOf = 0)
{
    public const int PreviewSize = 15;
    public bool Decidable => State == ReviewState.Open;
}

/// <summary>
/// One page each of the packet's open reviews of groups, its open reviews of accounts and its decided ones, by name; the counts and the deadline cover the
/// whole packet. The page numbers are the ones shown: a page past the end becomes the last one.
/// </summary>
internal sealed record PortalView(PortalStatus Status, PortalItem[] Open, PortalItem[] Accounts, PortalItem[] Done, int OpenCount, int AccountCount, int DoneCount,
    int OpenPage, int AccountPage, int DonePage, int Size, DateTimeOffset? Deadline)
{
    public bool MoreOpen => (long)OpenPage * Size < OpenCount;
    public bool MoreAccounts => (long)AccountPage * Size < AccountCount;
    public bool MoreDone => (long)DonePage * Size < DoneCount;
    public static PortalView Empty(PortalStatus status) => new(status, [], [], [], 0, 0, 0, 1, 1, 1, 1, null);
}

internal sealed record PortalGroup(PortalItem Item, SnapshotData Snapshot, DateTimeOffset CapturedAt, PortalChange[] Changes);

/// <summary>A membership change that started a change review, as the owner sees it.</summary>
public sealed record PortalChange(DateTimeOffset At, ChangeKind Kind, string? MemberName, string? MemberAddress, ObjectKind? MemberKind)
{
    public const int Limit = 200;
}

public sealed partial class ReviewService
{
    private const int TokenSize = 32;
    private static string Digest(ReadOnlySpan<byte> token) => Convert.ToHexString(SHA256.HashData(token));

    internal async Task<ReviewCredential?> ExchangeAsync(string encoded, CancellationToken ct)
    {
        if (encoded.Length != 43)
            return null;
        byte[] bytes;
        try { bytes = WebEncoders.Base64UrlDecode(encoded); }
        catch (FormatException) { return null; }
        string digest;
        try
        {
            if (bytes.Length != TokenSize || !encoded.Equals(WebEncoders.Base64UrlEncode(bytes), StringComparison.Ordinal))
                return null;
            digest = Digest(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var now = time.GetUtcNow();
        var link = await db.PacketLinks.AsNoTracking().Where(l => l.Digest == digest && l.RevokedAt == null &&
                (l.ExpiresAt == null || l.ExpiresAt > now))
            .Select(l => new { l.Id, l.PacketId }).SingleOrDefaultAsync(ct);
        if (link is not null)
            return new ReviewCredential(link.PacketId, link.Id);
        // An invitation mailed before packets opens the packet its review is in now, if it still goes to the same mailbox.
        var legacy = await (from invitation in db.Invitations.AsNoTracking()
                            join review in db.Reviews.AsNoTracking() on invitation.ReviewId equals review.Id
                            join packet in db.Packets.AsNoTracking() on review.PacketId equals packet.Id
                            where invitation.Digest == digest && invitation.RevokedAt == null &&
                                (invitation.ExpiresAt == null || invitation.ExpiresAt > now) && packet.Email == invitation.Email
                            select new { invitation.Id, PacketId = packet.Id }).SingleOrDefaultAsync(ct);
        return legacy is null ? null : new ReviewCredential(legacy.PacketId, -legacy.Id);
    }

    /// <summary>
    /// The packet behind a session, or null when the session's link was revoked or expired. Closing the packet revokes its
    /// links too, but a session that was valid until then still shows what was decided.
    /// </summary>
    private async Task<ReviewPacket?> PacketAsync(ReviewCredential credential, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var packet = await db.Packets.AsNoTracking().SingleOrDefaultAsync(p => p.Id == credential.PacketId, ct);
        if (packet is null)
            return null;
        if (credential.CredentialId > 0)
            return await db.PacketLinks.AsNoTracking().AnyAsync(l => l.Id == credential.CredentialId && l.PacketId == packet.Id &&
                (l.RevokedAt == null || l.RevokedAt >= packet.ClosedAt) && (l.ExpiresAt == null || l.ExpiresAt > now), ct) ? packet : null;
        var invitationId = -credential.CredentialId;
        return await db.Invitations.AsNoTracking().AnyAsync(i => i.Id == invitationId && i.RevokedAt == null &&
            (i.ExpiresAt == null || i.ExpiresAt > now) && i.Email == packet.Email, ct) ? packet : null;
    }

    internal async Task<PortalView> PortalAsync(ReviewCredential credential, int openPage, int accountPage, int donePage, int size, CancellationToken ct)
    {
        var packet = await PacketAsync(credential, ct);
        if (packet is null)
            return PortalView.Empty(PortalStatus.Invalid);
        if (packet.OwnerId is null)
            return PortalView.Empty(PortalStatus.Fallback);
        // Names and states of the whole packet are cheap; members are read for the reviews on the page only.
        var rows = (await (from review in db.Reviews.AsNoTracking()
                           join groupObject in db.Objects.AsNoTracking() on review.GroupId equals groupObject.Id
                           where review.PacketId == packet.Id && review.Version > 0 && review.State != ReviewState.Expired && review.State != ReviewState.Cancelled
                           select new { review.Id, review.State, review.Deadline, groupObject.Name, Account = groupObject.Kind == ObjectKind.User }).ToArrayAsync(ct))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Id).ToArray();
        var open = rows.Where(r => r.State is ReviewState.Open or ReviewState.Blocked).ToArray();
        var done = rows.Where(r => r.State is ReviewState.Approved or ReviewState.IssueReported).Select(r => r.Id).ToArray();
        var groups = open.Where(r => !r.Account).Select(r => r.Id).ToArray();
        var accounts = open.Where(r => r.Account).Select(r => r.Id).ToArray();
        (openPage, var openIds) = PageOf(groups, openPage, size);
        (accountPage, var accountIds) = PageOf(accounts, accountPage, size);
        (donePage, var doneIds) = PageOf(done, donePage, size);
        return new PortalView(open.Length == 0 ? PortalStatus.Done : PortalStatus.Ready,
            await ItemsAsync(packet.Id, openIds, true, ct), await ItemsAsync(packet.Id, accountIds, false, ct), await ItemsAsync(packet.Id, doneIds, false, ct),
            groups.Length, accounts.Length, done.Length, openPage, accountPage, donePage, size, open.Select(r => r.Deadline).Where(d => d is not null).Min());
    }

    private static (int Page, long[] Ids) PageOf(long[] ids, int page, int size)
    {
        page = Math.Clamp(page, 1, Math.Max(1, (ids.Length + size - 1) / size));
        return (page, ids.Skip((page - 1) * size).Take(size).ToArray());
    }

    internal async Task<PortalGroup?> PortalGroupAsync(ReviewCredential credential, long reviewId, CancellationToken ct)
    {
        var packet = await PacketAsync(credential, ct);
        if (packet is not { OwnerId: not null })
            return null;
        var item = (await ItemsAsync(packet.Id, [reviewId], false, ct)).SingleOrDefault();
        if (item is null)
            return null;
        var snapshot = await db.Snapshots.AsNoTracking().Where(s => s.ReviewId == reviewId && s.Version == item.Version)
            .Select(s => new { s.DataJson, s.CapturedAt }).SingleOrDefaultAsync(ct);
        if (snapshot is null)
            return null;
        var changes = item.ChangesFrom is { } from ? await ReviewChangesAsync(reviewId, from, PortalChange.Limit, ct) : [];
        return new PortalGroup(item, SnapshotData.Read(snapshot.DataJson), snapshot.CapturedAt, changes);
    }

    /// <summary>The member changes of a change review's group since the first change that started it.</summary>
    internal async Task<PortalChange[]> ReviewChangesAsync(long reviewId, DateTimeOffset since, int limit, CancellationToken ct)
    {
        var groupId = await db.Reviews.AsNoTracking().Where(r => r.Id == reviewId).Select(r => r.GroupId).SingleAsync(ct);
        return await (from change in db.Changes.AsNoTracking()
                      join member in db.Objects.AsNoTracking() on change.MemberId equals (long?)member.Id into members
                      from member in members.DefaultIfEmpty()
                      where change.GroupId == groupId && change.At >= since &&
                          (change.Kind == ChangeKind.MemberAdded || change.Kind == ChangeKind.MemberRemoved)
                      orderby change.At descending, change.Id descending
                      select new PortalChange(change.At, change.Kind, member == null ? null : member.Name,
                          member == null ? null : member.Address, member == null ? null : (ObjectKind?)member.Kind))
            .Take(limit).ToArrayAsync(ct);
    }

    /// <summary>
    /// Records the owner's decision for the selected groups. Each item names the snapshot version the owner saw; a group
    /// that changed since, or that no longer belongs to this owner, is skipped and stays open.
    /// </summary>
    internal async Task<(int Recorded, int Skipped)?> DecideAsync(ReviewCredential credential, IReadOnlyCollection<(long ReviewId, int Version)> items,
        ReviewDecision choice, string? comment, string? clientIp, CancellationToken ct)
    {
        if (items.Count == 0)
            throw new UserError("review.err.none");
        if (items.Count > MaxDecisions)
            throw new UserError("err.bulk-many", MaxDecisions);
        await CheckDecisionAsync(choice, comment, items, ct);
        // A decision is only accepted against a fresh owner check.
        await WarmReviewsAsync(items.Select(i => i.ReviewId).ToArray(), Freshness.Decision, ct);
        await using var tx = await db.WriteAsync(ct);
        var packet = await PacketAsync(credential, ct);
        if (packet is not { OwnerId: { } ownerId, ClosedAt: null })
            return null;
        var settings = await db.Settings.SingleAsync(ct);
        var actor = $"directory-user:{ownerId}";
        using var loaded = await BatchReviewsAsync(items.Select(i => i.ReviewId).ToArray(), ct);
        int recorded = 0, skipped = 0;
        foreach (var (reviewId, version) in items.Distinct())
        {
            var review = await db.Reviews.FindAsync([reviewId], ct);
            if (review is null || review.PacketId != packet.Id || !Active(review))
            {
                ++skipped;
                continue;
            }
            var ready = await ReconcileCurrentAsync(review, settings, Freshness.Decision, ct);
            if (!ready || review.PacketId != packet.Id || review.State != ReviewState.Open || review.Version != version)
            {
                ++skipped;
                continue;
            }
            await RecordAsync(review, choice, comment, actor, clientIp, time.GetUtcNow(), ct);
            ++recorded;
        }
        await ClosePacketIfDoneAsync(packet.Id, ct);
        await CommitAsync(tx, ct);
        return (recorded, skipped);
    }

    /// <summary>These reviews of the packet with their members and what changed, in the given order.</summary>
    private async Task<PortalItem[]> ItemsAsync(long packetId, long[] reviewIds, bool preview, CancellationToken ct)
    {
        if (reviewIds.Length == 0)
            return [];
        var rows = await (from review in db.Reviews.AsNoTracking()
                          join snapshot in db.Snapshots.AsNoTracking() on new { ReviewId = review.Id, review.Version } equals new { snapshot.ReviewId, snapshot.Version }
                          join config in db.GroupSettings.AsNoTracking() on review.GroupId equals config.GroupId into configs
                          from config in configs.DefaultIfEmpty()
                          join groupObject in db.Objects.AsNoTracking() on review.GroupId equals groupObject.Id
                          where review.PacketId == packetId && reviewIds.Contains(review.Id) && review.State != ReviewState.Expired &&
                              review.State != ReviewState.Cancelled
                          select new { review.Id, review.GroupId, review.Version, review.State, review.Deadline, snapshot.DataJson,
                              Description = config == null ? null : config.Description, review.ChangesFrom, Scope = groupObject.Detail })
            .ToArrayAsync(ct);
        var groups = rows.Select(r => r.GroupId).Distinct().ToArray();
        // The members each group had when it was last approved, for the change counts. Which approval that is comes first:
        // the members of all earlier ones would be a lot to read.
        var approved = (await (from decision in db.Decisions.AsNoTracking()
                               join review in db.Reviews.AsNoTracking() on decision.ReviewId equals review.Id
                               where groups.Contains(review.GroupId) && decision.Choice == ReviewDecision.Approve && review.PacketId != packetId
                               select new { review.GroupId, decision.ReviewId, decision.At }).ToArrayAsync(ct))
            .GroupBy(a => a.GroupId).ToDictionary(g => g.MaxBy(a => a.At)!.ReviewId, g => g.Key);
        var approvedIds = approved.Keys.ToArray();
        var previous = (await (from decision in db.Decisions.AsNoTracking()
                               join snapshot in db.Snapshots.AsNoTracking() on new { decision.ReviewId, decision.Version } equals new { snapshot.ReviewId, snapshot.Version }
                               where approvedIds.Contains(decision.ReviewId)
                               select new { decision.ReviewId, snapshot.DataJson }).ToArrayAsync(ct))
            .ToDictionary(s => approved[s.ReviewId], s => SnapshotData.Read(s.DataJson).Direct.Select(m => m.Id).ToHashSet());
        return rows.OrderBy(r => Array.IndexOf(reviewIds, r.Id)).Select(r =>
            {
                var data = SnapshotData.Read(r.DataJson);
                int? added = null, removed = null;
                if (previous.TryGetValue(r.GroupId, out var before))
                {
                    var now = data.Direct.Select(m => m.Id).ToHashSet();
                    added = now.Count(id => !before.Contains(id));
                    removed = before.Count(id => !now.Contains(id));
                }
                return new PortalItem(r.Id, r.Version, data.GroupName, data.SourceName, r.State, data.Direct.Length, data.Effective.Length,
                    added, removed, preview ? data.Direct.Take(PortalItem.PreviewSize).ToArray() : [], r.Deadline, r.Description, r.ChangesFrom, r.Scope,
                    data.Account, data.Account is null ? 0 : data.Groups.Length);
            }).ToArray();
    }
}
