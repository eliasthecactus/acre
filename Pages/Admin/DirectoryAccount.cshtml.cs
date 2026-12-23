using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Organization;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>One user account of a source: what the directory says about it, its folder and its reviews.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class DirectoryAccountModel(AcreDb db, OrganizationService organization, ReviewService reviews, ScheduleForecast forecasts) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? OwnerQuery { get; set; }

    public GroupRow Row { get; private set; } = null!;
    public SnapshotData Data { get; private set; } = null!;
    public Organization Organization { get; private set; } = null!;
    /// <summary>Who reviews the account: its own owner or that of its folder, or the next one up if it is their own account.</summary>
    public Ownership Owner { get; private set; } = null!;
    /// <summary>Whether a closer owner was passed over because the account is their own.</summary>
    public bool OwnAccount { get; private set; }
    public FolderRule? Rule { get; private set; }
    public long Placement { get; private set; }
    public Folder? Ignoring { get; private set; }
    public LinkedGroup? LinkedTo { get; private set; }
    public LinkedGroup[] Copies { get; private set; } = [];
    public OwnerPicker Picker { get; private set; } = null!;
    public ItemSchedule ScheduleCard { get; private set; } = null!;
    public Forecast? Upcoming { get; private set; }
    public Acre.Data.Review? ActiveReview { get; private set; }
    public long? FolderId => Row.Setting?.FolderId;
    public bool Reviewable => !Row.Group.Missing && Row.Source.Enabled && Row.Group.Enabled != false && Ignoring is null && LinkedTo is null;

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public Task<IActionResult> OnPostOwnerAsync(long id, long? ownerId, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupOwnerAsync(id, ownerId, Actor, ct), ct);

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

    public Task<IActionResult> OnPostPlacementAsync(long id, long? folderId, CancellationToken ct) =>
        SaveAsync(id, async () => folderId switch
        {
            null => throw new UserError("err.bulk-folder"),
            GroupModel.Automatic => await organization.ReleaseGroupsAsync([id], Actor, ct) > 0,
            0 => await organization.MoveGroupAsync(id, null, Actor, ct),
            _ => await organization.MoveGroupAsync(id, folderId, Actor, ct)
        }, ct);

    public Task<IActionResult> OnPostDescriptionAsync(long id, string? description, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupDescriptionAsync(id, description, Actor, ct), ct);

    public async Task<IActionResult> OnPostStartAsync(long id, CancellationToken ct)
    {
        try
        {
            if (!await db.Objects.AnyAsync(o => o.Id == id && o.Kind == ObjectKind.User, ct))
                return NotFound();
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
        if (!await db.Objects.AnyAsync(o => o.Id == id && o.Kind == ObjectKind.User, ct))
            return NotFound();
        try
        {
            Tell(await save() ? "notice.account-saved" : "notice.no-changes");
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
        // Another domain's object only stands for an account that has a page of its own.
        if (await AdminQueries.Accounts(db).SingleOrDefaultAsync(a => a.Group.Id == id && !a.Group.Foreign, ct) is not { } row)
            return NotFound();
        if (OwnerQuery?.Length > 200)
        {
            Error("err.owner-search");
            OwnerQuery = null;
        }
        Row = row;
        Data = (await AccountData.LoadAsync(db, [id], ct)).Describe(id);
        Organization = await Organization.LoadAsync(db, [row.Setting?.OwnerId], ct);
        Ignoring = Organization.Ignoring(FolderId);
        var ownerId = row.Setting?.OwnerId;
        var closest = Organization.Owner(ownerId, FolderId);
        Owner = Organization.Owner(ownerId, FolderId, (await AccountLinks.SelfAsync(db, [id], ct)).GetValueOrDefault(id));
        OwnAccount = Owner.UserId != closest.UserId;
        Picker = new OwnerPicker(ownerId, ownerId is null ? null : closest.User, await Organization.PickAsync(db, OwnerQuery, ct));
        var ruleId = row.Setting?.FolderRuleId;
        Rule = ruleId is null ? null : await db.FolderRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == ruleId, ct);
        Placement = row.Setting?.RootPinned == true ? 0 : ruleId is null && FolderId is { } chosen ? chosen : GroupModel.Automatic;
        if (row.LinkedToId is { } original)
            LinkedTo = await Linked(db.Objects.Where(o => o.Id == original)).SingleOrDefaultAsync(ct);
        var copies = await AccountLinks.Query(db).Where(l => l.OriginalId == id).Select(l => l.CopyId).Distinct().ToArrayAsync(ct);
        Copies = copies.Length == 0 ? [] : (await Linked(db.Objects.Where(o => copies.Contains(o.Id))).ToArrayAsync(ct))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Id).ToArray();
        ActiveReview = await db.Reviews.AsNoTracking().SingleOrDefaultAsync(r => r.GroupId == id &&
            (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        var installation = await db.Settings.AsNoTracking().Select(s => s.ScheduleJson).SingleAsync(ct);
        var (inherited, scheduleFolder) = FolderInheritance.Schedule(Organization.Folders.ToDictionary(f => f.Id), FolderId);
        var own = row.Setting?.ScheduleJson;
        var saved = ScheduleInput.From(ScheduleRule.Read(own ?? inherited ?? installation), own is not null, row.Setting?.PauseReason);
        var current = await SchedulePreview.ForAsync(forecasts, saved, id, null, null, ct);
        ScheduleCard = new ItemSchedule(posted ?? saved, preview ?? current, row.Setting, scheduleFolder is { } from ? Organization.Path(from, Ui) : null,
            Url.Page("DirectoryAccount", "SchedulePreview", new { id })!, Account: true);
        if (Reviewable)
            Upcoming = current.Forecast ?? await forecasts.AfterAsync(new ScheduleChange(id, null, null), ct);
        return Page();
    }

    private IQueryable<LinkedGroup> Linked(IQueryable<DirectoryObject> accounts) =>
        from item in accounts.AsNoTracking()
        join source in db.Sources.AsNoTracking() on item.SourceId equals source.Id
        select new LinkedGroup(item.Id, item.Name, source.Name);
}
