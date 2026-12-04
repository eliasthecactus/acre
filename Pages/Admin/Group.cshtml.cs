using Acre.Data;
using Acre.Infrastructure;
using Acre.Organization;
using Acre.Reviews;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class GroupModel(AcreDb db, OrganizationService organization, ReviewService reviews) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? OwnerQuery { get; set; }

    public GroupRow Row { get; private set; } = null!;
    public Organization Organization { get; private set; } = null!;
    public OwnerPicker Picker { get; private set; } = null!;
    public Ownership Owner { get; private set; } = null!;
    public long? FolderId { get; private set; }
    public ScheduleInput Schedule { get; private set; } = null!;
    public Acre.Data.Review? ActiveReview { get; private set; }

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public Task<IActionResult> OnPostOwnerAsync(long id, long? ownerId, CancellationToken ct) =>
        SaveAsync(id, () => organization.SetGroupOwnerAsync(id, ownerId, Actor, ct), ct);

    public Task<IActionResult> OnPostPlacementAsync(long id, long? folderId, CancellationToken ct) =>
        SaveAsync(id, () => organization.MoveGroupAsync(id, folderId, Actor, ct), ct);

    public Task<IActionResult> OnPostScheduleAsync(long id, ScheduleInput schedule, CancellationToken ct)
    {
        ScheduleRule? rule = null;
        if (schedule.Override && !schedule.TryRule(out rule, out var error))
            Error(error!);
        var reason = schedule.Paused ? AdminInput.Optional(schedule.PauseReason) : null;
        if (schedule.Paused && reason is null)
            Error("err.pause-reason");
        return SaveAsync(id, () => organization.SetGroupScheduleAsync(id, rule, reason, Actor, ct), ct);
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

    private async Task<IActionResult> ShowAsync(long id, CancellationToken ct)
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
        var ownerId = row.Setting?.OwnerId;
        Organization = await Organization.LoadAsync(db, [ownerId], ct);
        Owner = Organization.Owner(ownerId, FolderId);
        Picker = new OwnerPicker(ownerId, ownerId is null ? null : Owner.User, await Organization.PickAsync(db, OwnerQuery, ct));
        var global = await db.Settings.AsNoTracking().Select(s => s.ScheduleJson).SingleAsync(ct);
        var schedule = row.Setting?.ScheduleJson;
        Schedule = ScheduleInput.From(ScheduleRule.Read(schedule ?? global), schedule is not null, row.Setting?.PauseReason);
        ActiveReview = await db.Reviews.AsNoTracking().SingleOrDefaultAsync(r => r.GroupId == id &&
            (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        return Page();
    }
}
