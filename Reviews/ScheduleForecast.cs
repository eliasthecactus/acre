using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>A review item that takes part in schedules, with what decides when its next review starts.</summary>
/// <param name="Held">Was in an ignored folder when the worker last looked, or is an account it has not seen yet: occurrences that passed are skipped.</param>
public sealed record ScheduledItem(long Id, string? Rule, long? FolderId, DateTimeOffset? Last, bool Held = false);

/// <summary>A schedule as it would be after saving: for one review item, one folder, or the whole installation.</summary>
/// <param name="Rule">The own rule, or null to inherit.</param>
public sealed record ScheduleChange(long? GroupId, long? FolderId, ScheduleRule? Rule, bool Paused = false);

/// <summary>What a schedule leads to.</summary>
/// <param name="Rule">The rule that applies, its own or the inherited one.</param>
/// <param name="Next">The next occurrences, soonest first; none while paused.</param>
/// <param name="Latest">The latest occurrence that has already passed.</param>
/// <param name="Starts">Reviews that saving would start at once, because the latest occurrence passed without one.</param>
/// <param name="Replaced">Open reviews that those would close as expired.</param>
/// <param name="Due">Whether the review item's review is about to start anyway.</param>
/// <param name="Scheduled">Whether the review item takes part in schedules at all.</param>
/// <param name="Ignored">Whether the review item or folder is ignored, itself or through a folder above.</param>
public sealed record Forecast(ScheduleRule Rule, IReadOnlyList<DateTimeOffset> Next, DateTimeOffset? Latest, int Starts, int Replaced,
    bool Due, bool Scheduled, bool Paused, bool Ignored = false);

/// <summary>Predicts scheduled reviews with the same rules the worker starts them by.</summary>
public sealed class ScheduleForecast(AcreDb db, TimeProvider time)
{
    public const int Shown = 3;

    /// <summary>
    /// The review items the worker starts scheduled reviews for: present, not paused, and not a copy of one that is reviewed in
    /// its place. Accounts take part while they are enabled.
    /// </summary>
    internal static IQueryable<ScheduledItem> Items(AcreDb db, long? evenIfPaused = null) =>
        from obj in db.Objects.AsNoTracking()
        join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
        join config in db.GroupSettings.AsNoTracking() on obj.Id equals config.GroupId into configs
        from config in configs.DefaultIfEmpty()
        where (obj.Kind == ObjectKind.Group || (obj.Kind == ObjectKind.User && obj.Enabled != false)) &&
            !obj.Missing && !obj.Foreign && source.Enabled &&
            (config == null || config.PauseReason == null || obj.Id == evenIfPaused) &&
            !GroupLinks.Query(db).Any(l => l.CopyId == obj.Id) && !AccountLinks.Query(db).Any(l => l.CopyId == obj.Id)
        orderby obj.Id
        select new ScheduledItem(obj.Id, config == null ? null : config.ScheduleJson, config == null ? null : config.FolderId,
            config == null ? null : config.LastScheduledAt, (config != null && config.IgnoredAt != null) ||
            // A new account waits for the next occurrence, see ReviewService.TrackAsync.
            (obj.Kind == ObjectKind.User && (config == null || config.LastScheduledAt == null)));

    /// <summary>The items whose latest occurrence has passed without a review; never ignored ones.</summary>
    internal static List<long> Due(IEnumerable<ScheduledItem> items, IReadOnlyDictionary<long, Folder> folders, string global, DateTimeOffset now)
    {
        var latest = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        var due = new List<long>();
        foreach (var item in items)
        {
            if (item.Held || FolderInheritance.Ignoring(folders, item.FolderId) is not null)
                continue;
            var json = item.Rule ?? FolderInheritance.Schedule(folders, item.FolderId).Json ?? global;
            if (!latest.TryGetValue(json, out var occurrence))
            {
                var rule = ScheduleRule.Read(json);
                occurrence = Schedule.Validate(rule, out var zone) is null ? Schedule.Latest(rule, zone, now) : null;
                latest.Add(json, occurrence);
            }
            if (occurrence is not null && !(item.Last >= occurrence))
                due.Add(item.Id);
        }
        return due;
    }

    /// <summary>When the next scheduled review of one item starts, by its saved schedule.</summary>
    public async Task<Forecast> ItemAsync(long id, CancellationToken ct)
    {
        var saved = await db.GroupSettings.AsNoTracking().Where(g => g.GroupId == id).Select(g => new { g.ScheduleJson, g.PauseReason }).SingleOrDefaultAsync(ct);
        return await AfterAsync(new ScheduleChange(id, null, saved?.ScheduleJson is { } json ? ScheduleRule.Read(json) : null, saved?.PauseReason is not null), ct);
    }

    /// <summary>Compares the schedules after a change with the ones in force. The rule must be valid.</summary>
    public async Task<Forecast> AfterAsync(ScheduleChange change, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var global = await db.Settings.AsNoTracking().Select(s => s.ScheduleJson).SingleAsync(ct);
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var paused = change.GroupId is { } own && await db.GroupSettings.AnyAsync(g => g.GroupId == own && g.PauseReason != null, ct);
        var items = await Items(db, change.GroupId).ToArrayAsync(ct);
        var before = Due(items.Where(i => !paused || i.Id != change.GroupId), folders, global, now).ToHashSet();

        var json = change.Rule is null ? null : ScheduleRule.Write(change.Rule);
        string effective;
        var place = change.FolderId;
        if (change.GroupId is { } id)
        {
            var folder = items.FirstOrDefault(i => i.Id == id)?.FolderId ??
                await db.GroupSettings.Where(g => g.GroupId == id).Select(g => g.FolderId).SingleOrDefaultAsync(ct);
            place = folder;
            effective = json ?? FolderInheritance.Schedule(folders, folder).Json ?? global;
            items = items.Where(i => i.Id == id && !change.Paused).Select(i => i with { Rule = json }).ToArray();
        }
        else if (change.FolderId is { } folderId)
        {
            if (folders.TryGetValue(folderId, out var folder))
                folder.ScheduleJson = json;
            effective = FolderInheritance.Schedule(folders, folderId).Json ?? global;
        }
        else
            effective = global = json ?? global;

        var starts = Due(items, folders, global, now).Where(i => !before.Contains(i)).ToArray();
        var replaced = starts.Length == 0 ? 0 : await db.Reviews.CountAsync(r => starts.Contains(r.GroupId) &&
            (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        var rule = ScheduleRule.Read(effective);
        var valid = Schedule.Validate(rule, out var zone) is null;
        var ignored = FolderInheritance.Ignoring(folders, place) is not null;
        return new Forecast(rule, valid && !change.Paused && !ignored ? Schedule.Upcoming(rule, zone, now, Shown) : [], valid ? Schedule.Latest(rule, zone, now) : null,
            starts.Length, replaced, change.GroupId is { } item && before.Contains(item), items.Length > 0, change.Paused, ignored);
    }
}
