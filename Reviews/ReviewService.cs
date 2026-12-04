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

    public ReviewService(AcreDb db, OwnerDirectory owners, OwnershipMonitor monitor, AlertService alerts, AuditLog audit,
        SecretBox secrets, TimeProvider time)
    {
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
            throw new UserError("err.group-unavailable");
        if (await ActiveAsync(groupId, ct) is not null)
            throw new UserError("err.review-active");
        var rule = Rule(group.Setting, settings);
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
            throw new UserError("err.group-unavailable");
        review.ForceFallback = forceFallback;
        await RevokeAsync(review.Id, time.GetUtcNow(), ct);
        // Keep the request durable if coverage or verification temporarily prevents issuing a token.
        review.RoutedEmail = null;
        var ready = await ReconcileAsync(review, group, settings, Freshness.Interactive, ct);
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
                throw new UserError("err.group-unavailable");
            if (await ActiveAsync(review.GroupId, ct) is not null)
                throw new UserError("err.review-active");
            var rule = Rule(group.Setting, settings);
            if (Schedule.Validate(rule) is { } error)
                throw new UserError(error);
            await StartCoreAsync(group, settings, rule, null, actor, Freshness.Interactive, ct);
        }
        await CommitAsync(tx, ct);
    }

    /// <summary>Starts due scheduled reviews, then re-checks every unanswered review. Called by the worker.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is null)
            return;
        var due = await DueGroupsAsync(settings, ct);
        if (due.Count != 0)
        {
            await ownership.WarmAsync(due, Freshness.Background, ct, WarmBudget);
            foreach (var groupId in due)
            {
                await using var tx = await db.WriteAsync(ct);
                var group = await GroupAsync(groupId, ct);
                var current = await db.Settings.SingleAsync(ct);
                if (group is not null)
                    await AdvanceGroupAsync(group, current, Freshness.Background, ct);
                await CommitAsync(tx, ct);
                db.ChangeTracker.Clear();
            }
        }

        var active = await db.Reviews.AsNoTracking().Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.GroupId }).ToArrayAsync(ct);
        if (active.Length == 0)
            return;
        // A review whose owner could not be checked within the budget stays as it is until the next pass.
        await ownership.WarmAsync(active.Select(r => r.GroupId).Distinct().ToArray(), Freshness.Background, ct, WarmBudget);
        foreach (var candidate in active)
        {
            await using var tx = await db.WriteAsync(ct);
            var review = await db.Reviews.FindAsync([candidate.Id], ct);
            if (review is not null && Active(review))
                await ReconcileCurrentAsync(review, await db.Settings.SingleAsync(ct), Freshness.Background, ct);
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

    private async Task<IReadOnlyCollection<long>> DueGroupsAsync(Settings settings, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var global = ScheduleRule.Read(settings.ScheduleJson);
        var candidates = await (from obj in db.Objects.AsNoTracking()
                                join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                                join config in db.GroupSettings.AsNoTracking() on obj.Id equals config.GroupId into configs
                                from config in configs.DefaultIfEmpty()
                                where obj.Kind == ObjectKind.Group && !obj.Missing && !obj.Foreign && source.Enabled &&
                                    (config == null || config.PauseReason == null)
                                orderby obj.Id
                                select new { obj.Id, Rule = config == null ? null : config.ScheduleJson,
                                    Last = config == null ? null : config.LastScheduledAt }).ToArrayAsync(ct);
        var latest = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        var due = new List<long>();
        foreach (var candidate in candidates)
        {
            var json = candidate.Rule ?? settings.ScheduleJson;
            if (!latest.TryGetValue(json, out var occurrence))
            {
                var rule = candidate.Rule is null ? global : ScheduleRule.Read(candidate.Rule);
                occurrence = Schedule.Validate(rule, out var zone) is null ? Schedule.Latest(rule, zone, now) : null;
                latest.Add(json, occurrence);
            }
            if (occurrence is not null && !(candidate.Last >= occurrence))
                due.Add(candidate.Id);
        }
        return due;
    }

    // Call with the write lock held: check supersession, removal, graph completeness and route.
    internal async Task<bool> ReconcileCurrentAsync(Review review, Settings settings, Freshness freshness, CancellationToken ct)
    {
        if (!Active(review))
            return false;
        var group = await GroupAsync(review.GroupId, ct);
        if (group is null || !group.Available)
        {
            var reason = new Msg(group is { SourceEnabled: false } ? "close.source-disabled" : "close.group-removed");
            await CloseAsync(review, ReviewState.Cancelled, reason, Worker, time.GetUtcNow(), ct);
            await monitor.SetGroupAlertAsync(review.GroupId, null, ct);
            return false;
        }
        if (await AdvanceGroupAsync(group, settings, freshness, ct))
            return false;
        return await ReconcileAsync(review, group, settings, freshness, ct);
    }

    private async Task<bool> AdvanceGroupAsync(GroupContext group, Settings settings, Freshness freshness, CancellationToken ct)
    {
        if (!group.Available || group.Setting?.PauseReason is not null)
            return false;
        var rule = Rule(group.Setting, settings);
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
        DateTimeOffset? occurrence, string actor, Freshness freshness, CancellationToken ct)
    {
        var review = new Review
        {
            GroupId = group.Id, OccurrenceAt = occurrence, OpenedAt = time.GetUtcNow(), State = ReviewState.Blocked,
            ReminderDays = rule.ReminderDays, ResponseDays = rule.ResponseDays
        };
        db.Reviews.Add(review);
        await db.SaveChangesAsync(ct);
        var opened = await ReconcileAsync(review, group, settings, freshness, ct);
        audit.Record(actor, occurrence is null ? "review.start" : "review.schedule", Target(review.Id), opened ? "opened" : "blocked");
        return review;
    }

    private async Task<bool> ReconcileAsync(Review review, GroupContext group, Settings settings, Freshness freshness, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await MarkOverdueAsync(review, now, ct);
        if (await db.Invitations.AnyAsync(i => i.ReviewId == review.Id && i.RevokedAt == null && i.ExpiresAt <= now, ct))
        {
            await RevokeAsync(review.Id, now, ct);
            audit.Record(Worker, "review.link-expire", Target(review.Id));
        }
        var (graph, blocker) = await SnapshotCapture.ReadAsync(db, group.Id, now, settings.SnapshotHours, ct);
        await AlertAsync(review, "coverage", blocker, ct);
        var changed = false;
        if (graph is not null)
        {
            var previous = review.Version == 0 ? null : await db.Snapshots.AsNoTracking()
                .SingleAsync(s => s.ReviewId == review.Id && s.Version == review.Version, ct);
            if (previous?.Fingerprint != graph.Fingerprint)
            {
                changed = true;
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

        var route = await ownership.ReadAsync(review, group.Setting, settings, freshness, ct);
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
        if (changed || rerouted || !await db.Invitations.AnyAsync(i => i.ReviewId == review.Id && i.Version == review.Version, ct))
            await IssueAsync(review, route.Address!, now, ct);
        await QueueReminderAsync(review, now, ct);
        return true;
    }

    private async Task IssueAsync(Review review, string address, DateTimeOffset now, CancellationToken ct)
    {
        var token = RandomNumberGenerator.GetBytes(TokenSize);
        try
        {
            var invitation = new Invitation
            {
                ReviewId = review.Id, Version = review.Version, OwnerId = review.RoutedOwnerId, Email = address,
                IssuedAt = now, Digest = Digest(token), ExpiresAt = review.Deadline is { } deadline
                    ? (deadline <= now ? now : deadline).AddDays(1) : null
            };
            db.Invitations.Add(invitation);
            await db.SaveChangesAsync(ct);
            db.Outbox.Add(new OutboxJob
            {
                Key = $"invite:{invitation.Id}", Kind = JobKind.Invitation, State = JobState.Pending, CreatedAt = now, DueAt = now,
                ReviewId = review.Id, InvitationId = invitation.Id, ProtectedToken = secrets.Protect(WebEncoders.Base64UrlEncode(token))
            });
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private async Task QueueReminderAsync(Review review, DateTimeOffset now, CancellationToken ct)
    {
        if (review.ReminderQueued || review.FirstAcceptedAt is not { } accepted || review.Deadline <= now ||
            accepted.AddDays(review.ReminderDays) > now)
            return;
        // The reminder uses the same restricted browser session as the invitation. It intentionally
        // contains no bearer token: terminal invitation jobs have already shredded the raw value.
        var invitation = await db.Invitations.AsNoTracking().Where(i => i.ReviewId == review.Id &&
            i.Version == review.Version && i.RevokedAt == null && i.ExpiresAt > now)
            .OrderByDescending(i => i.Id).FirstOrDefaultAsync(ct);
        if (invitation is null || !await db.Outbox.AnyAsync(j => j.InvitationId == invitation.Id &&
            j.Kind == JobKind.Invitation && j.State == JobState.Accepted, ct))
            return;
        db.Outbox.Add(new OutboxJob
        {
            Key = $"reminder:{review.Id}", Kind = JobKind.Reminder, State = JobState.Pending,
            ReviewId = review.Id, InvitationId = invitation.Id, CreatedAt = now, DueAt = now
        });
        review.ReminderQueued = true;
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
        if (state != ReviewState.Expired)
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

    internal Task AlertAsync(Review review, string condition, Msg? message, CancellationToken ct) =>
        alerts.SetAsync($"review:{review.Id}:{condition}", message is null ? null : new Msg("alert.review", review.Id, message),
            $"/Admin/Review/{review.Id}", ct);

    internal async Task RejectOwnerAsync(Review review, Invitation invitation, Settings settings, CancellationToken ct)
    {
        review.RejectedOwnerId = invitation.OwnerId;
        review.RejectedOwnerEmail = invitation.Email;
        await ReconcileCurrentAsync(review, settings, Freshness.Background, ct);
    }

    internal static bool Active(Review review) => review.State is ReviewState.Open or ReviewState.Blocked;

    internal static bool Current(Review review, Invitation invitation) => invitation.RevokedAt is null &&
        invitation.ReviewId == review.Id && invitation.Version == review.Version && invitation.OwnerId == review.RoutedOwnerId &&
        string.Equals(invitation.Email, review.RoutedEmail, StringComparison.Ordinal);

    internal static string Target(long id) => $"review:{id}";

    private Task<Review?> ActiveAsync(long groupId, CancellationToken ct) => db.Reviews.SingleOrDefaultAsync(r =>
        r.GroupId == groupId && (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);

    private async Task<GroupContext?> GroupAsync(long groupId, CancellationToken ct)
    {
        var group = await (from obj in db.Objects.AsNoTracking()
                           join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                           where obj.Id == groupId && obj.Kind == ObjectKind.Group
                           select new { obj.Id, Missing = obj.Missing || obj.Foreign, SourceEnabled = source.Enabled }).SingleOrDefaultAsync(ct);
        return group is null ? null : new GroupContext(group.Id, group.Missing, group.SourceEnabled,
            await db.GroupSettings.FindAsync([groupId], ct));
    }

    private static ScheduleRule Rule(GroupSetting? setting, Settings settings) => ScheduleRule.Read(setting?.ScheduleJson ?? settings.ScheduleJson);

    private async Task CommitAsync(IDbContextTransaction tx, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private sealed record GroupContext(long Id, bool Missing, bool SourceEnabled, GroupSetting? Setting)
    {
        public bool Available => !Missing && SourceEnabled;
    }
}
