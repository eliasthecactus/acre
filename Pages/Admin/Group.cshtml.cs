using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Organization;
using Acre.Reviews;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Maintainer)]
public sealed class GroupModel(AcreDb db, OrganizationService organization, ReviewService reviews, ScheduleForecast forecasts) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? OwnerQuery { get; set; }

    public GroupRow Row { get; private set; } = null!;
    public Organization Organization { get; private set; } = null!;
    public OwnerPicker Picker { get; private set; } = null!;
    public Ownership Owner { get; private set; } = null!;
    public long? FolderId { get; private set; }
    /// <summary>The dynamic rule that chose the folder, or null.</summary>
    public FolderRule? Rule { get; private set; }
    /// <summary>The value of the placement select for "by the dynamic rules"; 0 is the root.</summary>
    public const long Automatic = -1;
    public long Placement { get; private set; }
    public ScheduleInput Schedule { get; private set; } = null!;
    /// <summary>What the schedule in the form leads to.</summary>
    public SchedulePreview Preview { get; private set; } = null!;
    /// <summary>When the next scheduled review starts, by the saved schedule.</summary>
    public Forecast Upcoming { get; private set; } = null!;
    public ItemSchedule ScheduleCard => new(Schedule, Preview, Row.Setting, ScheduleFolder is { } folder ? Organization.Path(folder.Id, Ui) : null,
        Url.Page("Group", "SchedulePreview", new { id = Row.Group.Id })!);
    public Acre.Data.Review? ActiveReview { get; private set; }
    public Acre.Administration.ChangeRow[] Changes { get; private set; } = [];
    /// <summary>The folder whose schedule the group follows without its own, or null for the installation's.</summary>
    public Folder? ScheduleFolder { get; private set; }
    /// <summary>The change policy the group would inherit, and the folder it comes from (null: installation-wide).</summary>
    public ChangePolicy InheritedPolicy { get; private set; }
    public Folder? PolicyFolder { get; private set; }
    /// <summary>The ignored folder that keeps the group from being reviewed, or null.</summary>
    public Folder? Ignoring { get; private set; }
    /// <summary>For an Entra copy: the AD group it is synchronized from, reviewed in its place.</summary>
    public LinkedGroup? LinkedTo { get; private set; }
    /// <summary>For an AD group: its Entra copies.</summary>
    public LinkedGroup[] Copies { get; private set; } = [];

    public const int RecentChanges = 10;

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public Task<IActionResult> OnPostOwnerAsync(long id, long? ownerId, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupOwnerAsync(id, ownerId, Actor, ct), ct);

    public Task<IActionResult> OnPostDescriptionAsync(long id, string? description, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupDescriptionAsync(id, description, Actor, ct), ct);

    public Task<IActionResult> OnPostChangesAsync(long id, ChangePolicy? changePolicy, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupChangePolicyAsync(id, changePolicy, Actor, ct), ct);

    public Task<IActionResult> OnPostPlacementAsync(long id, long? folderId, CancellationToken ct) =>
        SaveAsync(id, async () => folderId switch
        {
            null => throw new UserError("err.bulk-folder"),
            Automatic => await organization.ReleaseGroupsAsync([id], Actor, ct) > 0,
            0 => await organization.MoveGroupAsync(id, null, Actor, ct),
            _ => await organization.MoveGroupAsync(id, folderId, Actor, ct)
        }, ct);

    /// <summary>Asked for while the schedule is edited: its next dates and what saving would start. Saves nothing.</summary>
    public async Task<IActionResult> OnPostSchedulePreviewAsync(long id, ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        ModelState.Clear();
        return Partial("_SchedulePreview", await SchedulePreview.ForAsync(forecasts, schedule, id, null, confirmStarts, ct));
    }

    public async Task<IActionResult> OnPostScheduleAsync(long id, ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        ScheduleRule? rule = null;
        if (schedule.Override && !schedule.TryRule(out rule, out var error))
            Error(error!);
        var reason = schedule.Paused ? AdminInput.Optional(schedule.PauseReason) : null;
        if (schedule.Paused && reason is null)
            Error("err.pause-reason");
        var preview = await SchedulePreview.ForAsync(forecasts, schedule, id, null, confirmStarts, ct);
        if (preview.NeedsConsent)
            Error("err.schedule-starts", preview.Forecast!.Starts);
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct, schedule, preview);
        return await SaveAsync(id, () => organization.SetGroupScheduleAsync(id, rule, reason, Actor, ct), ct);
    }

    public async Task<IActionResult> OnPostStartAsync(long id, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            var reviewId = await reviews.StartAsync(id, Actor, ct);
            Tell("notice.review-started");
            return RedirectToPage("Review", new { id = reviewId });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> SaveAsync(long id, Func<Task<bool>> save, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            Tell(await save() ? "notice.group-saved" : "notice.no-changes");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long id, CancellationToken ct, ScheduleInput? posted = null, SchedulePreview? preview = null)
    {
        var row = await AdminQueries.Groups(db).SingleOrDefaultAsync(g => g.Group.Id == id, ct);
        if (row is null)
            return NotFound();
        if (OwnerQuery?.Length > 200)
        {
            Error("err.owner-search");
            OwnerQuery = null;
        }

        Row = row;
        FolderId = row.Setting?.FolderId;
        var ruleId = row.Setting?.FolderRuleId;
        Rule = ruleId is null ? null : await db.FolderRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == ruleId, ct);
        Placement = row.Setting?.RootPinned == true ? 0 : ruleId is null && FolderId is { } chosen ? chosen : Automatic;
        var ownerId = row.Setting?.OwnerId;
        Organization = await Organization.LoadAsync(db, [ownerId], ct);
        Owner = Organization.Owner(ownerId, FolderId);
        Ignoring = Organization.Ignoring(FolderId);
        Picker = new OwnerPicker(ownerId, ownerId is null ? null : Owner.User, await Organization.PickAsync(db, OwnerQuery, ct));
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        var folders = Organization.Folders.ToDictionary(f => f.Id);
        var (inheritedSchedule, scheduleFolder) = FolderInheritance.Schedule(folders, FolderId);
        ScheduleFolder = Organization.Folder(scheduleFolder);
        var schedule = row.Setting?.ScheduleJson;
        Schedule = ScheduleInput.From(ScheduleRule.Read(schedule ?? inheritedSchedule ?? settings.ScheduleJson), schedule is not null, row.Setting?.PauseReason);
        var current = await SchedulePreview.ForAsync(forecasts, Schedule, id, null, null, ct);
        Preview = preview ?? current;
        Schedule = posted ?? Schedule;
        var (inheritedPolicy, policyFolder) = FolderInheritance.Policy(folders, FolderId);
        InheritedPolicy = inheritedPolicy ?? settings.ChangePolicy;
        PolicyFolder = Organization.Folder(policyFolder);
        ActiveReview = await db.Reviews.AsNoTracking().SingleOrDefaultAsync(r => r.GroupId == id &&
            (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        if (row.LinkedToId is { } original)
            LinkedTo = await Linked(db.Objects.Where(o => o.Id == original)).SingleOrDefaultAsync(ct);
        // The review of the AD group covers its copy.
        Upcoming = await forecasts.ItemAsync(LinkedTo?.Id ?? id, ct);
        var copies = await GroupLinks.Query(db).Where(l => l.OriginalId == id).Select(l => l.CopyId).Distinct().ToArrayAsync(ct);
        Copies = copies.Length == 0 ? [] : (await Linked(db.Objects.Where(o => copies.Contains(o.Id))).ToArrayAsync(ct))
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Id).ToArray();
        Changes = await Acre.Administration.ChangeHistory.Newest(Acre.Administration.ChangeHistory.Query(db).Where(c => c.GroupId == id))
            .Take(RecentChanges).ToArrayAsync(ct);
        return Page();
    }

    private IQueryable<LinkedGroup> Linked(IQueryable<DirectoryObject> groups) =>
        from item in groups.AsNoTracking()
        join source in db.Sources.AsNoTracking() on item.SourceId equals source.Id
        select new LinkedGroup(item.Id, item.Name, source.Name);
}

public sealed record LinkedGroup(long Id, string Name, string Source);
