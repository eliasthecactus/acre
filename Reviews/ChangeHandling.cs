using System.Text.Json;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// Acts on membership changes recorded by directory syncs, by the policy each group follows (its own, its nearest
/// folder's, or the installation's): Record only marks them handled, Review starts a review of the group, and Mail
/// collects them into a summary per owner at the configured local times, at most twice a day.
/// </summary>
public sealed partial class ReviewService
{
    private const int HandledChunk = 1_000;

    private sealed record PendingChange(long Id, long GroupId, DateTimeOffset At, ChangeKind Kind);

    private async Task HandleChangesAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        var (pending, policies) = await PendingChangesAsync(settings, ct);
        if (pending.Length == 0)
        {
            // A mail time without changes still passes: later changes wait for the next one.
            await ChangeMailsAsync(ct);
            return;
        }

        // Groups whose changes start a review: check their owners before taking the write lock.
        var reviewGroups = pending.Where(c => policies[c.GroupId] == ChangePolicy.Review && Reviewable(c.Kind))
            .Select(c => c.GroupId).Distinct().ToArray();
        if (reviewGroups.Length > 0)
            await ownership.WarmAsync(reviewGroups, Freshness.Background, ct, WarmBudget);

        await using (var tx = await db.WriteAsync(ct))
        {
            var current = await db.Settings.SingleAsync(ct);
            (pending, policies) = await PendingChangesAsync(current, ct);
            var handled = new List<long>();
            foreach (var changes in pending.Where(c => policies[c.GroupId] != ChangePolicy.Mail).GroupBy(c => c.GroupId))
            {
                if (policies[changes.Key] == ChangePolicy.Review && changes.Where(c => Reviewable(c.Kind)).Select(c => c.At).DefaultIfEmpty().Min() is var first &&
                    first != default)
                    await ChangeReviewAsync(changes.Key, current, first, ct);
                handled.AddRange(changes.Select(c => c.Id));
            }
            await MarkHandledAsync(handled, ct);
            await CommitAsync(tx, ct);
        }
        db.ChangeTracker.Clear();
        await ChangeMailsAsync(ct);
    }

    private static bool Reviewable(ChangeKind kind) => kind is ChangeKind.MemberAdded or ChangeKind.MemberRemoved or ChangeKind.GroupAdded;

    /// <summary>The unhandled changes, oldest first, and the policy of every group they belong to.</summary>
    private async Task<(PendingChange[] Changes, Dictionary<long, ChangePolicy> Policies)> PendingChangesAsync(Settings settings, CancellationToken ct)
    {
        var pending = await db.Changes.AsNoTracking().Where(c => c.HandledAt == null).OrderBy(c => c.Id)
            .Select(c => new PendingChange(c.Id, c.GroupId, c.At, c.Kind)).ToArrayAsync(ct);
        if (pending.Length == 0)
            return ([], []);
        var groupIds = pending.Select(c => c.GroupId).Distinct().ToArray();
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var configs = await db.GroupSettings.AsNoTracking().Where(g => groupIds.Contains(g.GroupId))
            .Select(g => new { g.GroupId, g.ChangePolicy, g.FolderId }).ToDictionaryAsync(g => g.GroupId, ct);
        // The changes of an Entra copy also show on its AD group, which acts on them: the copy only records them.
        var copies = (await GroupLinks.Query(db).Where(l => groupIds.Contains(l.CopyId)).Select(l => l.CopyId).ToArrayAsync(ct)).ToHashSet();
        var policies = groupIds.ToDictionary(id => id, id =>
        {
            if (copies.Contains(id))
                return ChangePolicy.Record;
            var config = configs.GetValueOrDefault(id);
            if (FolderInheritance.Ignoring(folders, config?.FolderId) is not null)
                return ChangePolicy.Record;
            return FolderInheritance.ChangePolicy(folders, config?.ChangePolicy, config?.FolderId, settings.ChangePolicy);
        });
        return (pending, policies);
    }

    /// <summary>
    /// Starts a review because the group's members changed. An active review already follows the changes through its
    /// snapshot; a paused, unavailable or misconfigured group gets none.
    /// </summary>
    private async Task ChangeReviewAsync(long groupId, Settings settings, DateTimeOffset first, CancellationToken ct)
    {
        var group = await GroupAsync(groupId, ct);
        if (group is null || !group.Available || group.Setting?.PauseReason is not null || await ActiveAsync(groupId, ct) is not null)
            return;
        var rule = await RuleAsync(group.Setting, settings, ct);
        if (Schedule.Validate(rule) is not null)
            return;
        await StartCoreAsync(group, settings, rule, null, Worker, Freshness.Background, ct, first);
    }

    private async Task MarkHandledAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var chunk in ids.Chunk(HandledChunk))
            await db.Changes.Where(c => chunk.Contains(c.Id)).ExecuteUpdateAsync(u => u.SetProperty(c => c.HandledAt, now), ct);
    }

    /// <summary>The latest configured mail time at or before now, in the installation's time zone, as UTC (PostgreSQL stores no offset).</summary>
    internal static DateTimeOffset? LatestChangeSlot(string? times, TimeZoneInfo zone, DateTimeOffset now)
    {
        var parsed = ChangeMail.Parse(times) ?? ChangeMail.Parse(ChangeMail.DefaultTimes)!;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateTimeOffset? latest = null;
        foreach (var day in new[] { today, today.AddDays(-1) })
            foreach (var at in parsed)
            {
                var local = day.ToDateTime(at);
                // A time skipped by a daylight saving change is sent at the first valid minute after it.
                while (zone.IsInvalidTime(local))
                    local = local.AddMinutes(1);
                var slot = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
                if (slot <= now && (latest is null || slot > latest))
                    latest = slot;
            }
        return latest;
    }

    /// <summary>
    /// At each mail time, queues one summary per recipient for the changes of groups that follow the Mail policy:
    /// to the group's effective owner when that person has a usable mailbox, otherwise to the fallback mailbox.
    /// </summary>
    private async Task ChangeMailsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var probe = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (LatestChangeSlot(probe.ChangeMailTimes, SiteDefaults.ZoneOf(probe.ScheduleJson), now) is not { } slot ||
            probe.ChangeMailSlotAt >= slot)
            return;

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.ChangeMailSlotAt >= slot)
            return;
        settings.ChangeMailSlotAt = slot;
        var (pending, policies) = await PendingChangesAsync(settings, ct);
        var mail = pending.Where(c => policies[c.GroupId] == ChangePolicy.Mail).ToArray();
        if (mail.Length > 0)
        {
            var recipients = await RecipientsAsync(mail.Select(c => c.GroupId).Distinct().ToArray(), settings.FallbackEmail, ct);
            foreach (var batch in mail.GroupBy(c => recipients[c.GroupId]))
            {
                var ids = batch.OrderBy(c => c.Id).Select(c => c.Id).ToArray();
                var payload = new ChangeMailPayload(batch.Key.Email, batch.Key.Fallback, ids.Take(ChangeMailPayload.ListLimit).ToArray(), ids.Length);
                db.Outbox.Add(new OutboxJob
                {
                    // The fallback mailbox can also be an owner's address: owner and fallback summaries are separate mails.
                    Key = $"changes:{slot.UtcTicks}:{(batch.Key.Fallback ? "fallback" : "owner")}:{batch.Key.Email}", Kind = JobKind.Changes, State = JobState.Pending,
                    CreatedAt = now, DueAt = now, Payload = JsonSerializer.Serialize(payload)
                });
            }
            await MarkHandledAsync(mail.Select(c => c.Id).ToArray(), ct);
        }
        await CommitAsync(tx, ct);
    }

    private async Task<Dictionary<long, (string Email, bool Fallback)>> RecipientsAsync(long[] groupIds, string fallback, CancellationToken ct)
    {
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var configs = await db.GroupSettings.AsNoTracking().Where(g => groupIds.Contains(g.GroupId))
            .Select(g => new { g.GroupId, g.OwnerId, g.FolderId }).ToDictionaryAsync(g => g.GroupId, ct);
        var owners = groupIds.ToDictionary(id => id, id =>
        {
            var config = configs.GetValueOrDefault(id);
            return EffectiveOwner.Of(folders, config?.OwnerId, config?.FolderId);
        });
        var ownerIds = owners.Values.OfType<long>().Distinct().ToArray();
        var usable = await (from person in db.Objects.AsNoTracking()
                            join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
                            where ownerIds.Contains(person.Id) && person.Kind == ObjectKind.User && !person.Missing && !person.Foreign &&
                                person.Enabled == true && source.Enabled && source.LastSuccessAt != null && person.Address != null
                            select new { person.Id, person.Address }).ToArrayAsync(ct);
        var addresses = usable.Where(p => Input.IsMailbox(p.Address)).ToDictionary(p => p.Id, p => p.Address!.ToLowerInvariant());
        return owners.ToDictionary(o => o.Key, o => o.Value is { } owner && addresses.TryGetValue(owner, out var address)
            ? (address, false) : (fallback.ToLowerInvariant(), true));
    }
}
