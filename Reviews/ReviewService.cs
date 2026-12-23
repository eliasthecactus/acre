using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Acre.Reviews;

/// <summary>
/// Review lifecycle: scheduling, snapshots, routing, invitations, decisions and supersession. Live owner checks are
/// warmed before the write lock is taken, so directory latency never holds up other writers.
/// </summary>
public sealed partial class ReviewService
{
    private const string Worker = "worker";
    private static readonly TimeSpan WarmBudget = TimeSpan.FromSeconds(45);
    private readonly AcreDb db;
    private readonly OwnershipMonitor monitor;
    private readonly AlertService alerts;
    private readonly AuditLog audit;
    private readonly SecretBox secrets;
    private readonly TimeProvider time;
    private readonly Ownership ownership;
    private readonly MailPolicy mailPolicy;

    public ReviewService(AcreDb db, OwnerDirectory owners, OwnershipMonitor monitor, AlertService alerts, AuditLog audit,
        SecretBox secrets, MailPolicy mailPolicy, TimeProvider time)
    {
        this.mailPolicy = mailPolicy;
        this.db = db;
        this.monitor = monitor;
        this.alerts = alerts;
        this.audit = audit;
        this.secrets = secrets;
        this.time = time;
        ownership = new Ownership(db, owners);
    }

    public async Task<long> StartAsync(long groupId, string actor, CancellationToken ct)
    {
        await ownership.WarmAsync([groupId], Freshness.Interactive, ct);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleOrDefaultAsync(ct) ?? throw new UserError("err.setup-first");
        var group = await GroupAsync(groupId, ct);
        if (group is null || !group.Available)
            throw Unavailable(group);
        if (await ActiveAsync(groupId, ct) is not null)
            throw new UserError("err.review-active");
        var rule = await RuleAsync(group.Setting, settings, ct);
        if (Schedule.Validate(rule) is { } error)
            throw new UserError(error);
        var review = await StartCoreAsync(group, settings, rule, null, actor, Freshness.Interactive, ct);
        await CommitAsync(tx, ct);
        return review.Id;
    }

    public async Task ReissueAsync(long reviewId, bool forceFallback, string actor, CancellationToken ct)
    {
        await WarmReviewsAsync([reviewId], Freshness.Interactive, ct);
        await using var tx = await db.WriteAsync(ct);
        var review = await db.Reviews.FindAsync([reviewId], ct);
        if (review is null || !Active(review))
            throw new UserError("err.reissue-unanswered");
        var settings = await db.Settings.SingleAsync(ct);
        var group = await GroupAsync(review.GroupId, ct);
        if (group is null || !group.Available)
            throw Unavailable(group);
        review.ForceFallback = forceFallback;
        if (!forceFallback)
        {
            // Sending again is also how an administrator retries a mailbox that rejected mail and has been repaired since.
            // If it still rejects, the review goes back to the fallback mailbox.
            review.RejectedOwnerId = null;
            review.RejectedOwnerEmail = null;
        }
        await RevokeAsync(review.Id, time.GetUtcNow(), ct);
        // Keep the request durable if coverage or verification temporarily prevents issuing a token.
        review.RoutedEmail = null;
        var ready = await ReconcileAsync(review, group, settings, Freshness.Interactive, ct);
        if (ready && !forceFallback)
            await ResendAsync(review, time.GetUtcNow(), ct);
        audit.Record(actor, forceFallback ? "review.reroute" : "review.reissue", Target(review.Id), ready ? "queued" : "waiting");
        await CommitAsync(tx, ct);
    }

    public async Task ResolveAsync(long reviewId, string? note, bool requestNew, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(note) || note.Length > 8000)
            throw new UserError("err.resolution-note");
        if (requestNew)
            await WarmReviewsAsync([reviewId], Freshness.Interactive, ct);
        await using var tx = await db.WriteAsync(ct);
        var review = await db.Reviews.FindAsync([reviewId], ct);
        if (review is not { State: ReviewState.IssueReported })
            throw new UserError("err.issue-only");
        if (review.ResolutionNote is not null)
            throw new UserError("err.resolution-exists");
        review.ResolutionNote = note.Trim();
        audit.Record(actor, "review.resolve", Target(review.Id));
        await AlertAsync(review, "issue", null, ct);
        if (requestNew)
        {
            var settings = await db.Settings.SingleAsync(ct);
            var group = await GroupAsync(review.GroupId, ct);
            if (group is null || !group.Available)
                throw Unavailable(group);
            if (await ActiveAsync(review.GroupId, ct) is not null)
                throw new UserError("err.review-active");
            var rule = await RuleAsync(group.Setting, settings, ct);
            if (Schedule.Validate(rule) is { } error)
                throw new UserError(error);
            await StartCoreAsync(group, settings, rule, null, actor, Freshness.Interactive, ct);
        }
        await CommitAsync(tx, ct);
    }

    /// <summary>Starts due scheduled reviews, re-checks every unanswered review, then plans packet mail. Called by the worker.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is null)
            return;
        await TrackAsync(ct);
        var due = await DueGroupsAsync(settings, ct);
        if (due.Count != 0)
        {
            await ownership.WarmAsync(due, Freshness.Background, ct, WarmBudget);
            foreach (var groupIds in due.Chunk(BatchSize))
            {
                await using var tx = await db.WriteAsync(ct);
                var current = await db.Settings.SingleAsync(ct);
                using (await BatchAsync(groupIds, ct))
                    foreach (var groupId in groupIds)
                        if (await GroupAsync(groupId, ct) is { } group)
                            await AdvanceGroupAsync(group, current, Freshness.Background, ct);
                await CommitAsync(tx, ct);
                db.ChangeTracker.Clear();
            }
        }

        // A failure while acting on membership changes must not stop reviews from being reconciled and mailed.
        ExceptionDispatchInfo? changeFailure = null;
        try
        {
            await HandleChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            changeFailure = ExceptionDispatchInfo.Capture(ex);
        }
        db.ChangeTracker.Clear();
        await ReconcileActiveAsync(ct);
        db.ChangeTracker.Clear();
        await ResolveUnneededAsync(ct);
        await DirectoryAlertsAsync(ct);
        await PlanMailAsync(ct);
        // Rethrown at the end so the worker still raises its alert.
        changeFailure?.Throw();
    }

    /// <summary>How long owner checks of a source must keep failing before the administrators are alerted.</summary>
    internal static readonly TimeSpan OwnerAlertDelay = TimeSpan.FromMinutes(30);
    internal const string OwnerChecksAlert = "directory:owner-checks";
    internal const string StaleDataAlert = "directory:stale-reviews";

    // Set by the last reconcile pass: at least one review waits because directory data is too old.
    private bool staleSeen;

    /// <summary>
    /// One alert per condition instead of one per group or review, so a directory outage cannot flood the dashboard
    /// or the fallback mailbox. The messages carry no counts: a changing number would re-announce the alert.
    /// </summary>
    private async Task DirectoryAlertsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var failing = ownership.FailingSince().Where(f => now - f.Value >= OwnerAlertDelay).ToArray();
        await using var tx = await db.WriteAsync(ct);
        Msg? owners = null;
        if (failing.Length > 0)
        {
            var ids = failing.Select(f => f.Key).ToArray();
            var names = await db.Sources.AsNoTracking().Where(s => ids.Contains(s.Id)).OrderBy(s => s.Name).Select(s => s.Name).ToArrayAsync(ct);
            if (names.Length > 0)
                owners = new Msg("alert.owner-checks", string.Join(", ", names), failing.Min(f => f.Value));
        }
        await alerts.SetAsync(OwnerChecksAlert, owners, "/Admin/Reviews?status=blocked", ct);
        var hours = await db.Settings.AsNoTracking().Select(s => s.SnapshotHours).SingleAsync(ct);
        await alerts.SetAsync(StaleDataAlert, staleSeen ? new Msg("alert.stale-data", hours) : null, "/Admin/Reviews?status=blocked", ct);
        await CommitAsync(tx, ct);
    }

    private async Task ReconcileActiveAsync(CancellationToken ct)
    {
        staleSeen = false;
        var active = await db.Reviews.AsNoTracking().Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.GroupId }).ToArrayAsync(ct);
        if (active.Length == 0)
            return;
        // A review whose owner could not be checked within the budget stays as it is until the next pass.
        await ownership.WarmAsync(active.Select(r => r.GroupId).Distinct().ToArray(), Freshness.Background, ct, WarmBudget);
        foreach (var candidates in active.Chunk(BatchSize))
        {
            await using var tx = await db.WriteAsync(ct);
            var settings = await db.Settings.SingleAsync(ct);
            using (await BatchAsync(candidates.Select(r => r.GroupId).ToArray(), ct))
                foreach (var candidate in candidates)
                    if (await db.Reviews.FindAsync([candidate.Id], ct) is { } review && Active(review))
                        await ReconcileCurrentAsync(review, settings, Freshness.Background, ct);
            await CommitAsync(tx, ct);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Settles reports that an account is no longer needed once a synchronization saw it disabled or gone. An account that
    /// was only taken out of its folder, or whose source is turned off, may still be active, so its report stays open.
    /// </summary>
    private async Task ResolveUnneededAsync(CancellationToken ct)
    {
        var settled = from review in db.Reviews
                      join account in db.Objects on review.GroupId equals account.Id
                      where review.State == ReviewState.IssueReported && review.ResolutionNote == null &&
                          account.Kind == ObjectKind.User && (account.Missing || account.Enabled == false)
                      orderby review.Id
                      select new { review, account.Missing };
        var ids = await settled.Select(r => r.review.Id).ToArrayAsync(ct);
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            await using var tx = await db.WriteAsync(ct);
            // Read again under the lock: an administrator may have recorded a resolution meanwhile.
            foreach (var (review, missing) in (await settled.Where(r => chunk.Contains(r.review.Id)).ToArrayAsync(ct)).Select(r => (r.review, r.Missing)))
            {
                review.ResolutionNote = new Msg(missing ? "resolution.account-removed" : "resolution.account-disabled", time.GetUtcNow()).Encode();
                audit.Record(Worker, "review.resolve", Target(review.Id));
                await AlertAsync(review, "issue", null, ct);
            }
            await CommitAsync(tx, ct);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>Warms live owner checks for these reviews. Runs without the write lock.</summary>
    internal async Task WarmReviewsAsync(IReadOnlyCollection<long> reviewIds, Freshness freshness, CancellationToken ct)
    {
        var ids = reviewIds.ToArray();
        var groups = await db.Reviews.AsNoTracking().Where(r => ids.Contains(r.Id) && !r.ForceFallback)
            .Select(r => r.GroupId).Distinct().ToArrayAsync(ct);
        await ownership.WarmAsync(groups, freshness, ct, WarmBudget);
    }

    /// <summary>
    /// Marks groups that are now in an ignored folder, and lets go of those that no longer are: their next review starts at
    /// the next occurrence, so the ones that passed while they were ignored count as done. An account seen for the first
    /// time counts from now as well: the first sync of a directory must not start thousands of reviews at once. Runs before
    /// due reviews are looked for; until then such items count as held.
    /// </summary>
    private async Task TrackAsync(CancellationToken ct)
    {
        var unseen = db.Objects.Where(o => o.Kind == ObjectKind.User && !o.Foreign && !db.GroupSettings.Any(g => g.GroupId == o.Id && g.LastScheduledAt != null));
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var ignored = folders.Keys.Where(id => FolderInheritance.Ignoring(folders, id) is not null).ToArray();
        if (ignored.Length == 0 && !await db.GroupSettings.AnyAsync(g => g.IgnoredAt != null, ct) &&
            !await unseen.AnyAsync(ct))
            return;
        await using var tx = await db.WriteAsync(ct);
        // Read again under the lock: a folder may have changed since.
        folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        ignored = folders.Keys.Where(id => FolderInheritance.Ignoring(folders, id) is not null).ToArray();
        var now = time.GetUtcNow();
        // In one statement: a directory can have tens of thousands of accounts.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "GroupSettings" ("GroupId", "RootPinned", "LastScheduledAt")
            SELECT "Id", FALSE, {now} FROM "Objects" WHERE "Kind" = {(int)ObjectKind.User} AND NOT "Foreign"
            ON CONFLICT ("GroupId") DO UPDATE SET "LastScheduledAt" = EXCLUDED."LastScheduledAt" WHERE "GroupSettings"."LastScheduledAt" IS NULL
            """, ct);
        await db.GroupSettings.Where(g => g.IgnoredAt == null && g.FolderId != null && ignored.Contains(g.FolderId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(g => g.IgnoredAt, now), ct);
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        foreach (var group in await db.GroupSettings.Where(g => g.IgnoredAt != null &&
            (g.FolderId == null || !ignored.Contains(g.FolderId.Value))).ToListAsync(ct))
        {
            group.IgnoredAt = null;
            var rule = ScheduleRule.Read(FolderInheritance.ScheduleJson(folders, group, settings));
            if (Schedule.Validate(rule, out var zone) is null && Schedule.Latest(rule, zone, now) is { } passed &&
                !(group.LastScheduledAt >= passed))
                group.LastScheduledAt = passed;
        }
        await CommitAsync(tx, ct);
        db.ChangeTracker.Clear();
    }

    private async Task<IReadOnlyCollection<long>> DueGroupsAsync(Settings settings, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        return ScheduleForecast.Due(await ScheduleForecast.Items(db).ToArrayAsync(ct), folders, settings.ScheduleJson, now);
    }

    // Call with the write lock held: check supersession, removal, graph completeness and route.
    internal async Task<bool> ReconcileCurrentAsync(Review review, Settings settings, Freshness freshness, CancellationToken ct)
    {
        if (!Active(review))
            return false;
        var group = await GroupAsync(review.GroupId, ct);
        if (group is null || !group.Available)
        {
            await CloseAsync(review, ReviewState.Cancelled, new Msg(CloseKey(group)), Worker, time.GetUtcNow(), ct);
            await monitor.SetGroupAlertAsync(review.GroupId, null, ct);
            return false;
        }
        if (await AdvanceGroupAsync(group, settings, freshness, ct))
            return false;
        return await ReconcileAsync(review, group, settings, freshness, ct);
    }

    private async Task<bool> AdvanceGroupAsync(GroupContext group, Settings settings, Freshness freshness, CancellationToken ct)
    {
        // Occurrences that passed while the group was ignored, or before an account was first seen, are skipped by TrackAsync, not started here.
        if (!group.Available || group.Setting?.PauseReason is not null || group.Setting?.IgnoredAt is not null ||
            (group.Account && group.Setting?.LastScheduledAt is null))
            return false;
        var rule = await RuleAsync(group.Setting, settings, ct);
        if (Schedule.Validate(rule, out var zone) is not null)
            return false;
        var now = time.GetUtcNow();
        if (Schedule.Latest(rule, zone, now) is not { } occurrence || group.Setting?.LastScheduledAt >= occurrence)
            return false;
        var config = group.Setting;
        if (config is null)
        {
            config = new GroupSetting { GroupId = group.Id };
            db.GroupSettings.Add(config);
        }
        config.LastScheduledAt = occurrence;
        if (await db.Reviews.AnyAsync(r => r.GroupId == group.Id && r.OccurrenceAt == occurrence, ct))
            return false;

        if (await ActiveAsync(group.Id, ct) is { } previous)
        {
            await MarkOverdueAsync(previous, now, ct);
            var reason = new Msg(previous.Overdue ? "close.superseded-overdue"
                : previous.Deadline is null ? "close.superseded-unsent" : "close.superseded");
            await CloseAsync(previous, ReviewState.Expired, reason, Worker, now, ct);
            // Release the partial unique index before inserting its successor, in the same transaction.
            await db.SaveChangesAsync(ct);
        }
        await StartCoreAsync(group with { Setting = config }, settings, rule, occurrence, Worker, freshness, ct);
        return true;
    }

    private async Task<Review> StartCoreAsync(GroupContext group, Settings settings, ScheduleRule rule,
        DateTimeOffset? occurrence, string actor, Freshness freshness, CancellationToken ct, DateTimeOffset? changesFrom = null)
    {
        var review = new Review
        {
            GroupId = group.Id, OccurrenceAt = occurrence, OpenedAt = time.GetUtcNow(), State = ReviewState.Blocked,
            ReminderDays = rule.ReminderDays, ResponseDays = rule.ResponseDays, ChangesFrom = changesFrom
        };
        db.Reviews.Add(review);
        await db.SaveChangesAsync(ct);
        var opened = await ReconcileAsync(review, group, settings, freshness, ct);
        audit.Record(actor, changesFrom is not null ? "review.changes" : occurrence is null ? "review.start" : "review.schedule",
            Target(review.Id), opened ? "opened" : "blocked");
        return review;
    }

    private async Task<bool> ReconcileAsync(Review review, GroupContext group, Settings settings, Freshness freshness, CancellationToken ct)
    {
        var ready = await RouteAsync(review, group, settings, freshness, ct);
        await SyncPacketAsync(review, time.GetUtcNow(), ct);
        return ready;
    }

    private async Task<bool> RouteAsync(Review review, GroupContext group, Settings settings, Freshness freshness, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await MarkOverdueAsync(review, now, ct);
        if (batch?.Uninvited(review.Id) != true && await db.Invitations.AnyAsync(i => i.ReviewId == review.Id && i.RevokedAt == null && i.ExpiresAt <= now, ct))
        {
            await RevokeAsync(review.Id, now, ct);
            audit.Record(Worker, "review.link-expire", Target(review.Id));
        }
        var covered = batch is not null && batch.Covers(group.Id) ? batch : null;
        var (graph, blocker) = group.Account
            ? (covered?.Accounts ?? await AccountData.LoadAsync(db, [group.Id], ct)).Read(group.Id, now, settings.SnapshotHours)
            : covered is not null ? covered.Memberships.Read(group.Id, now, settings.SnapshotHours)
            : await SnapshotCapture.ReadAsync(db, group.Id, now, settings.SnapshotHours, ct);
        // Data that is too old means a source stopped synchronizing: one alert covers every review, see DirectoryAlertsAsync.
        var stale = blocker is not null && blocker.Key.EndsWith("-stale", StringComparison.Ordinal);
        staleSeen |= stale;
        await AlertAsync(review, "coverage", stale ? null : blocker, ct);
        if (graph is not null)
        {
            var previous = review.Version == 0 ? null : batch?.Fingerprint(review) ?? await db.Snapshots.AsNoTracking()
                .Where(s => s.ReviewId == review.Id && s.Version == review.Version).Select(s => s.Fingerprint).SingleAsync(ct);
            if (previous != graph.Fingerprint)
            {
                ++review.Version;
                db.Snapshots.Add(new Snapshot
                {
                    ReviewId = review.Id, Version = review.Version, CapturedAt = graph.At,
                    DataJson = JsonSerializer.Serialize(graph.Data), Fingerprint = graph.Fingerprint
                });
                await RevokeAsync(review.Id, now, ct);
                if (previous is not null)
                    audit.Record(Worker, "review.snapshot-replace", Target(review.Id));
            }
        }

        var route = await ownership.ReadAsync(review, group.Setting, settings, freshness, ct, covered?.Owners, group.Self);
        if (route.Pending)
        {
            // No recent live check: conclude nothing. Only a different configured owner withdraws the current link.
            if (review.RoutedOwnerId != route.OwnerId)
            {
                if (review.RoutedEmail is not null)
                    await RevokeAsync(review.Id, now, ct);
                review.RoutedOwnerId = route.OwnerId;
                review.RoutedEmail = null;
                review.State = ReviewState.Blocked;
            }
            if (review.State == ReviewState.Blocked)
                review.RouteReason = route.Reason;
            return false;
        }

        // For accounts, the monitor raises one alert for each owner instead.
        if (!group.Account)
            await monitor.SetGroupAlertAsync(group.Id, route.Reason, ct);
        review.RouteReason = route.Reason;
        if (!route.Verified)
        {
            // A verification outage isn't evidence that a previously verified owner was removed.
            // A different configured owner, however, cannot keep the previously assigned owner's link.
            if (review.RoutedOwnerId is not null && review.RoutedOwnerId != route.OwnerId)
            {
                await RevokeAsync(review.Id, now, ct);
                review.RoutedEmail = null;
            }
            review.State = ReviewState.Blocked;
            return false;
        }
        var rerouted = !route.Matches(review);
        if (rerouted)
        {
            if (review.RoutedEmail is not null)
            {
                await RevokeAsync(review.Id, now, ct);
                audit.Record(Worker, "review.route-change", Target(review.Id));
            }
            review.RoutedOwnerId = route.OwnerId;
            review.RoutedEmail = null;
        }
        if (graph is null || !Input.IsMailbox(route.Address))
        {
            review.State = ReviewState.Blocked;
            return false;
        }
        review.State = ReviewState.Open;
        review.RoutedEmail = route.Address;
        return true;
    }

    private async Task MarkOverdueAsync(Review review, DateTimeOffset now, CancellationToken ct)
    {
        if (review.Overdue || review.Deadline is not { } deadline || deadline > now)
            return;
        review.Overdue = true;
        await AlertAsync(review, "overdue", new Msg("review.overdue-alert"), ct);
        audit.Record(Worker, "review.overdue", Target(review.Id));
    }

    private async Task CloseAsync(Review review, ReviewState state, Msg reason, string actor, DateTimeOffset now, CancellationToken ct)
    {
        review.State = state;
        review.ClosedAt = now;
        review.CloseReason = reason.Encode();
        await RevokeAsync(review.Id, now, ct);
        await AlertAsync(review, "coverage", null, ct);
        await AlertAsync(review, "delivery", null, ct);
        await AlertAsync(review, "overdue", null, ct);
        audit.Record(actor, $"review.{state.ToString().ToLowerInvariant()}", Target(review.Id), review.CloseReason);
    }

    private async Task RevokeAsync(long reviewId, DateTimeOffset now, CancellationToken ct)
    {
        var active = await db.Invitations.Where(i => i.ReviewId == reviewId && i.RevokedAt == null).ToListAsync(ct);
        foreach (var invitation in active)
            invitation.RevokedAt ??= now;
        var pending = await db.Outbox.Where(j => j.ReviewId == reviewId && j.State == JobState.Pending).ToListAsync(ct);
        foreach (var job in pending)
        {
            job.State = JobState.Cancelled;
            job.ProtectedToken = null;
        }
    }

    private static readonly string[] AlertConditions = ["coverage", "delivery", "overdue", "issue"];

    private static string AlertKey(long reviewId, string condition) => $"review:{reviewId}:{condition}";

    internal Task AlertAsync(Review review, string condition, Msg? message, CancellationToken ct) =>
        alerts.SetAsync(AlertKey(review.Id, condition), message is null ? null : new Msg("alert.review", review.Id, message),
            $"/Admin/Review/{review.Id}", ct);

    /// <summary>The owner's mailbox definitively rejected a packet mail: every review in the packet goes to the fallback.</summary>
    internal async Task RejectPacketAsync(ReviewPacket packet, Settings settings, CancellationToken ct)
    {
        if (packet.OwnerId is null)
            return;
        var reviews = await db.Reviews.Where(r => r.PacketId == packet.Id && (r.State == ReviewState.Open || r.State == ReviewState.Blocked))
            .ToListAsync(ct);
        foreach (var review in reviews)
        {
            review.RejectedOwnerId = packet.OwnerId;
            review.RejectedOwnerEmail = packet.Email;
            await ReconcileCurrentAsync(review, settings, Freshness.Background, ct);
        }
        await ClosePacketIfDoneAsync(packet.Id, ct);
    }

    internal static bool Active(Review review) => review.State is ReviewState.Open or ReviewState.Blocked;

    internal static string Target(long id) => $"review:{id}";

    private Task<Review?> ActiveAsync(long groupId, CancellationToken ct) => db.Reviews.SingleOrDefaultAsync(r =>
        r.GroupId == groupId && (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);

    private async Task<GroupContext?> GroupAsync(long groupId, CancellationToken ct)
    {
        if (batch is not null && batch.Covers(groupId))
            return batch.Groups.TryGetValue(groupId, out var known)
                ? known with { Setting = db.GroupSettings.Local.FindEntry(groupId)?.Entity } : null;
        var group = await (from obj in db.Objects.AsNoTracking()
                           join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                           where obj.Id == groupId && (obj.Kind == ObjectKind.Group || obj.Kind == ObjectKind.User)
                           select new { obj.Id, obj.Kind, obj.Enabled, Missing = obj.Missing || obj.Foreign, SourceEnabled = source.Enabled }).SingleOrDefaultAsync(ct);
        if (group is null)
            return null;
        var linked = await GroupLinks.Query(db).Concat(AccountLinks.Query(db)).AnyAsync(l => l.CopyId == groupId, ct);
        var self = group.Kind == ObjectKind.User ? (await AccountLinks.SelfAsync(db, [groupId], ct)).GetValueOrDefault(groupId) : null;
        var setting = await db.GroupSettings.FindAsync([groupId], ct);
        var ignored = setting?.FolderId is { } folder &&
            FolderInheritance.Ignoring(await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct), folder) is not null;
        return new GroupContext(group.Id, group.Kind, group.Missing, group.SourceEnabled, linked, ignored, group.Enabled == false, setting, self);
    }

    private async Task<ScheduleRule> RuleAsync(GroupSetting? setting, Settings settings, CancellationToken ct)
    {
        if (setting?.ScheduleJson is { } own)
            return ScheduleRule.Read(own);
        var folders = batch?.Owners.Folders ?? await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        return ScheduleRule.Read(FolderInheritance.ScheduleJson(folders, setting, settings));
    }

    private async Task CommitAsync(IDbContextTransaction tx, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>A review item: a group, or an account.</summary>
    /// <param name="Linked">An Entra copy of an AD group or account: reviewed through that one only.</param>
    /// <param name="Ignored">In an ignored folder, or below one: not reviewed at all.</param>
    /// <param name="Disabled">Only matters for accounts: whether a disabled account is still needed is no question.</param>
    /// <param name="Self">For an account: the accounts of the same person, who does not review it.</param>
    private sealed record GroupContext(long Id, ObjectKind Kind, bool Missing, bool SourceEnabled, bool Linked, bool Ignored, bool Disabled,
        GroupSetting? Setting, IReadOnlySet<long>? Self)
    {
        public bool Account => Kind == ObjectKind.User;
        public bool Available => !Missing && SourceEnabled && !Linked && !Ignored && !(Account && Disabled);
    }

    private static string CloseKey(GroupContext? group) => group switch
    {
        null => "close.group-removed",
        { Linked: true } => group.Account ? "close.account-linked" : "close.group-linked",
        { SourceEnabled: false } => "close.source-disabled",
        { Missing: true } => "close.group-removed",
        { Ignored: true } => "close.group-ignored",
        _ => "close.account-disabled"
    };

    private static UserError Unavailable(GroupContext? group) => new(group switch
    {
        { Linked: true } => group.Account ? "err.account-linked" : "err.group-linked",
        null or { Missing: true } or { SourceEnabled: false } => "err.group-unavailable",
        { Ignored: true } => "err.group-ignored",
        _ => "err.account-disabled"
    });
}
