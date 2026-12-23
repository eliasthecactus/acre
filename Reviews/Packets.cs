using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// Packets: every open review joins the packet of its recipient and schedule occurrence, and mail is planned per packet,
/// never per review. Changes to a review (a new snapshot, a reroute) send nothing by themselves.
/// </summary>
public sealed partial class ReviewService
{
    /// <summary>Puts the review into the packet that matches its current route, or takes it out. Call with the write lock held.</summary>
    private async Task SyncPacketAsync(Review review, DateTimeOffset now, CancellationToken ct)
    {
        var packet = review.PacketId is { } id ? await db.Packets.FindAsync([id], ct) : null;
        // A blocked review keeps its packet while its route is unchanged; a different recipient never inherits it.
        if (packet is { ClosedAt: null } && review.RoutedEmail is not null && packet.OwnerId == review.RoutedOwnerId &&
            string.Equals(packet.Email, review.RoutedEmail, StringComparison.Ordinal))
            return;
        if (packet is not null)
        {
            review.PacketId = null;
            review.AnnouncedAt = null;
            packet.ChangedAt = now;
        }
        if (review.State != ReviewState.Open || review.RoutedEmail is not { } email)
            return;

        // Reuse the packet of this recipient and occurrence, also one that closed within a day, so a late arrival
        // becomes a follow-up instead of another first mail.
        var recent = now - MailPolicy.FollowUpInterval;
        var target = db.Packets.Local.Where(p => p.OwnerId == review.RoutedOwnerId && p.Email == email &&
                p.OccurrenceAt == review.OccurrenceAt && (p.ClosedAt == null || p.ClosedAt > recent)).MaxBy(p => p.Id)
            ?? await db.Packets.Where(p => p.OwnerId == review.RoutedOwnerId && p.Email == email && p.OccurrenceAt == review.OccurrenceAt &&
                    (p.ClosedAt == null || p.ClosedAt > recent)).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
        if (target is null)
        {
            target = new ReviewPacket { OwnerId = review.RoutedOwnerId, Email = email, OccurrenceAt = review.OccurrenceAt, OpenedAt = now, ChangedAt = now };
            db.Packets.Add(target);
            await db.SaveChangesAsync(ct);
        }
        target.ClosedAt = null;
        target.ChangedAt = now;
        review.PacketId = target.Id;
        review.AnnouncedAt = null;
    }

    /// <summary>Queues the mails that are due: first mails, daily follow-ups and reminders. Called by the worker.</summary>
    public async Task PlanMailAsync(CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = time.GetUtcNow();
        var packets = await db.Packets.Where(p => p.ClosedAt == null).OrderBy(p => p.Id).ToListAsync(ct);
        if (packets.Count > 0)
        {
            var ids = packets.Select(p => p.Id).ToArray();
            var reviews = (await db.Reviews.AsNoTracking()
                .Where(r => r.PacketId != null && ids.Contains(r.PacketId.Value) && (r.State == ReviewState.Open || r.State == ReviewState.Blocked))
                .Select(r => new { PacketId = r.PacketId!.Value, r.State, r.AnnouncedAt, r.FirstAcceptedAt, r.Deadline, r.ReminderDays })
                .ToArrayAsync(ct)).ToLookup(r => r.PacketId);
            var pending = (await db.Outbox.AsNoTracking().Where(j => j.State == JobState.Pending && j.PacketId != null && ids.Contains(j.PacketId.Value))
                .Select(j => j.PacketId!.Value).Distinct().ToArrayAsync(ct)).ToHashSet();
            var routing = (await db.Reviews.AsNoTracking().Where(r => r.State == ReviewState.Blocked && r.PacketId == null)
                .Select(r => r.OccurrenceAt).Distinct().ToArrayAsync(ct)).ToHashSet();
            foreach (var packet in packets)
            {
                var members = reviews[packet.Id].ToArray();
                var remindFrom = members.Where(r => r.State == ReviewState.Open && r.AnnouncedAt is not null && r.Deadline > now && r.FirstAcceptedAt is not null)
                    .Select(r => (DateTimeOffset?)r.FirstAcceptedAt!.Value.AddDays(r.ReminderDays)).Min();
                var facts = new PacketFacts(packet.OwnerId is null, packet.OpenedAt, packet.ChangedAt, packet.FirstMailAt, packet.LastMailAt,
                    packet.ReminderQueued, members.Length, members.Count(r => r.State == ReviewState.Open && r.AnnouncedAt is null),
                    pending.Contains(packet.Id), routing.Contains(packet.OccurrenceAt), remindFrom);
                switch (PacketPlan.Next(facts, now, mailPolicy.Settle))
                {
                    case PacketStep.Close: await ClosePacketAsync(packet, now, ct); break;
                    case PacketStep.Invite: await QueuePacketMailAsync(packet, JobKind.Invitation, now, ct); break;
                    case PacketStep.Update: await QueuePacketMailAsync(packet, JobKind.Update, now, ct); break;
                    case PacketStep.Remind: await QueuePacketMailAsync(packet, JobKind.Reminder, now, ct); break;
                }
            }
        }
        await CommitAsync(tx, ct);
    }

    private async Task QueuePacketMailAsync(ReviewPacket packet, JobKind kind, DateTimeOffset now, CancellationToken ct)
    {
        // Owners get a link; the fallback mailbox signs in to the administration instead, and reminders carry no token.
        var (linkId, protectedToken) = kind != JobKind.Reminder && packet.OwnerId is not null
            ? await IssueLinkAsync(packet, now, ct) : ((long?)null, (string?)null);
        db.Outbox.Add(new OutboxJob
        {
            Key = $"packet:{packet.Id}:{kind.ToString().ToLowerInvariant()}:{now.UtcTicks}", Kind = kind, State = JobState.Pending,
            CreatedAt = now, DueAt = now, PacketId = packet.Id, LinkId = linkId, ProtectedToken = protectedToken
        });
        if (kind == JobKind.Reminder)
            packet.ReminderQueued = true;
        else
        {
            packet.FirstMailAt ??= now;
            packet.LastMailAt = now;
        }
        audit.Record(Worker, $"packet.{kind.ToString().ToLowerInvariant()}", PacketTarget(packet.Id), "queued");
    }

    private async Task<(long? LinkId, string? ProtectedToken)> IssueLinkAsync(ReviewPacket packet, DateTimeOffset now, CancellationToken ct)
    {
        var token = RandomNumberGenerator.GetBytes(TokenSize);
        try
        {
            var link = new PacketLink { PacketId = packet.Id, Digest = Digest(token), IssuedAt = now };
            db.PacketLinks.Add(link);
            await db.SaveChangesAsync(ct);
            return (link.Id, secrets.Protect(WebEncoders.Base64UrlEncode(token)));
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    /// <summary>
    /// Prepares a failed packet mail for another try: its token was erased, so it gets a new link in place of the one that
    /// was never delivered. False when the packet is closed. Call with the write lock held.
    /// </summary>
    internal async Task<bool> RenewMailAsync(OutboxJob job, CancellationToken ct)
    {
        if (job.PacketId is not { } id || await db.Packets.FindAsync([id], ct) is not { ClosedAt: null } packet)
            return false;
        if (job.LinkId is not { } linkId)
            return true;
        var now = time.GetUtcNow();
        if (await db.PacketLinks.FindAsync([linkId], ct) is { } undelivered)
            undelivered.RevokedAt ??= now;
        (job.LinkId, job.ProtectedToken) = await IssueLinkAsync(packet, now, ct);
        return true;
    }

    private async Task ClosePacketAsync(ReviewPacket packet, DateTimeOffset now, CancellationToken ct)
    {
        packet.ClosedAt = now;
        foreach (var link in await db.PacketLinks.Where(l => l.PacketId == packet.Id && l.RevokedAt == null).ToListAsync(ct))
            link.RevokedAt = now;
        foreach (var job in await db.Outbox.Where(j => j.PacketId == packet.Id && j.State == JobState.Pending).ToListAsync(ct))
        {
            job.State = JobState.Cancelled;
            job.ProtectedToken = null;
        }
        await alerts.SetAsync(PacketAlert(packet.Id), null, null, ct);
    }

    /// <summary>Closes the packet when nothing in it is active any more. Call with the write lock held, after saving.</summary>
    private async Task ClosePacketIfDoneAsync(long? packetId, CancellationToken ct)
    {
        if (packetId is not { } id || await db.Packets.FindAsync([id], ct) is not { ClosedAt: null } packet)
            return;
        await db.SaveChangesAsync(ct);
        if (!await db.Reviews.AnyAsync(r => r.PacketId == id && (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct))
            await ClosePacketAsync(packet, time.GetUtcNow(), ct);
    }

    /// <summary>An administrator asked for this review to be announced again: one mail for its packet, now.</summary>
    private async Task ResendAsync(Review review, DateTimeOffset now, CancellationToken ct)
    {
        if (review.PacketId is not { } id || await db.Packets.FindAsync([id], ct) is not { ClosedAt: null } packet)
            return;
        review.AnnouncedAt = null;
        var pending = await db.Outbox.AsNoTracking().Where(j => j.PacketId == id && j.State == JobState.Pending &&
            (j.Kind == JobKind.Invitation || j.Kind == JobKind.Update)).Select(j => j.LinkId).ToArrayAsync(ct);
        // The new mail replaces every link sent before; the link of a mail still waiting in the queue is the new one.
        foreach (var link in await db.PacketLinks.Where(l => l.PacketId == id && l.RevokedAt == null && !pending.Contains(l.Id)).ToListAsync(ct))
            link.RevokedAt = now;
        if (pending.Length > 0)
            return;
        await QueuePacketMailAsync(packet, packet.FirstMailAt is null ? JobKind.Invitation : JobKind.Update, now, ct);
    }

    /// <summary>Records a decision and closes the review. Call with the write lock held, after reconciling it.</summary>
    private async Task RecordAsync(Review review, ReviewDecision choice, string? comment, string actor, string? clientIp, DateTimeOffset now, CancellationToken ct)
    {
        var issue = choice == ReviewDecision.Issue;
        db.Decisions.Add(new Decision
        {
            ReviewId = review.Id, Version = review.Version, Choice = choice, Actor = actor, At = now,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), Late = review.Deadline is { } deadline && now >= deadline,
            ClientIp = clientIp
        });
        var setting = await db.GroupSettings.FindAsync([review.GroupId], ct);
        if (setting is null)
            db.GroupSettings.Add(setting = new GroupSetting { GroupId = review.GroupId });
        setting.LastReviewedAt = now;
        // Both callers have loaded the batch of this review.
        var account = batch?.Groups.GetValueOrDefault(review.GroupId) is { Account: true };
        await CloseAsync(review, issue ? ReviewState.IssueReported : ReviewState.Approved,
            new Msg((issue, account) switch { (true, true) => "close.account-unneeded", (true, false) => "close.issue", (false, true) => "close.account-needed", _ => "close.approved" }), actor, now, ct);
        if (issue)
            await AlertAsync(review, "issue", account
                ? new Msg("review.account-alert", await db.Objects.AsNoTracking().Where(o => o.Id == review.GroupId).Select(o => o.Name).SingleAsync(ct))
                : new Msg("review.issue-alert"), ct);
    }

    /// <summary>
    /// An administrator decides reviews that went to the fallback mailbox. Each item names the snapshot version the
    /// administrator saw; a review that changed since is skipped. Returns how many were recorded and skipped.
    /// </summary>
    public async Task<(int Recorded, int Skipped)> DecideAsAdminAsync(IReadOnlyCollection<(long ReviewId, int Version)> items,
        ReviewDecision choice, string? comment, string actor, string? clientIp, CancellationToken ct)
    {
        if (items.Count == 0)
            throw new UserError("err.bulk-none");
        if (items.Count > MaxDecisions)
            throw new UserError("err.bulk-many", MaxDecisions);
        await CheckDecisionAsync(choice, comment, items, ct);
        await WarmReviewsAsync(items.Select(i => i.ReviewId).ToArray(), Freshness.Decision, ct);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        int recorded = 0, skipped = 0;
        using var loaded = await BatchReviewsAsync(items.Select(i => i.ReviewId).ToArray(), ct);
        var packets = new HashSet<long>();
        foreach (var (reviewId, version) in items.Distinct())
        {
            var review = await db.Reviews.FindAsync([reviewId], ct);
            if (review is null || !Active(review))
            {
                ++skipped;
                continue;
            }
            var ready = await ReconcileCurrentAsync(review, settings, Freshness.Decision, ct);
            if (!ready || review.State != ReviewState.Open || review.Version != version)
            {
                ++skipped;
                continue;
            }
            if (review.PacketId is { } packetId)
                packets.Add(packetId);
            await RecordAsync(review, choice, comment, actor, clientIp, time.GetUtcNow(), ct);
            ++recorded;
        }
        foreach (var packetId in packets)
            await ClosePacketIfDoneAsync(packetId, ct);
        await CommitAsync(tx, ct);
        return (recorded, skipped);
    }

    internal const int MaxDecisions = 500;

    /// <summary>
    /// An administrator cancels active reviews. Owners are not notified; links stop working and packets without active
    /// reviews close. The groups get their next review at the next scheduled occurrence. Works in batches so the
    /// scheduler is not held up.
    /// </summary>
    public async Task<(int Cancelled, int Skipped)> CancelAsAdminAsync(IReadOnlyCollection<long> reviewIds, string actor, CancellationToken ct)
    {
        if (reviewIds.Count == 0)
            throw new UserError("err.bulk-none");
        int cancelled = 0, skipped = 0;
        foreach (var batch in reviewIds.Distinct().Chunk(MaxDecisions))
        {
            await using var tx = await db.WriteAsync(ct);
            var now = time.GetUtcNow();
            var packets = new HashSet<long>();
            foreach (var reviewId in batch)
            {
                var review = await db.Reviews.FindAsync([reviewId], ct);
                if (review is null || !Active(review))
                {
                    ++skipped;
                    continue;
                }
                if (review.PacketId is { } packetId)
                    packets.Add(packetId);
                await CloseAsync(review, ReviewState.Cancelled, new Msg("close.admin-cancelled"), actor, now, ct);
                ++cancelled;
            }
            foreach (var packetId in packets)
                await ClosePacketIfDoneAsync(packetId, ct);
            await CommitAsync(tx, ct);
            db.ChangeTracker.Clear();
        }
        return (cancelled, skipped);
    }

    private async Task CheckDecisionAsync(ReviewDecision choice, string? comment, IReadOnlyCollection<(long ReviewId, int Version)> items, CancellationToken ct)
    {
        if (choice is not (ReviewDecision.Approve or ReviewDecision.Issue))
            throw new UserError("review.err.choice");
        // For an account the choice says it all: it is no longer needed. For a group someone has to know what is wrong.
        if (choice == ReviewDecision.Issue && string.IsNullOrWhiteSpace(comment))
        {
            var ids = items.Select(i => i.ReviewId).ToArray();
            if (await db.Reviews.AnyAsync(r => ids.Contains(r.Id) && db.Objects.Any(o => o.Id == r.GroupId && o.Kind != ObjectKind.User), ct))
                throw new UserError("review.err.comment");
        }
        if (comment is { Length: > 8000 })
            throw new UserError("review.err.comment-length", 8000);
    }

    internal static string PacketTarget(long id) => $"packet:{id}";
    internal static string PacketAlert(long id) => $"packet:{id}:delivery";
}
