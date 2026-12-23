using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Organization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>
/// The folder tree under one root and an overview of the selected folder, or of the root when no folder is selected.
/// The root is virtual: folders and groups without a parent sit in it, and its reviews go to the fallback mailbox.
/// </summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class FoldersModel(AcreDb db, OrganizationService organization, Acre.Reviews.ScheduleForecast forecasts) : AdminPage
{
    /// <summary>Rows shown in the exceptions and unplaced tables; bulk actions handle at most this many at once.</summary>
    public const int TableLimit = OrganizationService.MaxBulk;

    [BindProperty(SupportsGet = true)] public string? OwnerQuery { get; set; }
    /// <summary>Opens the create dialog for this parent (0 for the root) when the page is rendered by the server.</summary>
    [BindProperty(SupportsGet = true)] public long? Create { get; set; }

    public FolderInput Input { get; private set; } = new();
    public CreateInput NewFolder { get; private set; } = new();
    public Folder? Selected { get; private set; }
    public Organization Organization { get; private set; } = null!;
    public OwnerPicker Picker { get; private set; } = null!;
    public OwnerPicker CreatePicker { get; private set; } = null!;
    public Ownership Owner { get; private set; } = null!;
    public FolderTree Tree { get; private set; } = null!;
    public FolderInsights Insights { get; private set; } = null!;
    /// <summary>The latest changes of groups in the folder's subtree, or of all groups on the root.</summary>
    public Acre.Administration.ChangeRow[] Changes { get; private set; } = [];
    public string FallbackEmail { get; private set; } = "";
    /// <summary>All groups placed directly in the selected folder, removed ones included: they move when it is deleted.</summary>
    public int PlacedGroups { get; private set; }
    /// <summary>Those of them that a dynamic rule placed: deleting the folder asks what happens to them.</summary>
    public int RulePlaced { get; private set; }
    /// <summary>The dynamic rules that fill the selected folder.</summary>
    public FolderRule[] Rules { get; private set; } = [];
    public ScheduleInput Schedule { get; private set; } = new();
    /// <summary>What the schedule in the form leads to.</summary>
    public SchedulePreview Preview { get; private set; } = null!;
    /// <summary>When the next scheduled reviews start, by the saved schedule; null on the root.</summary>
    public Acre.Reviews.Forecast? Upcoming { get; private set; }
    /// <summary>For the selected folder: the ancestor whose schedule and change policy it inherits (null: installation-wide).</summary>
    public Folder? ScheduleFolder { get; private set; }
    public ChangePolicy InheritedPolicy { get; private set; }
    public Folder? PolicyFolder { get; private set; }
    public IEnumerable<Folder> ValidParents => Organization.Folders.Where(f => Selected is null || !Organization.IsDescendantOrSelf(f.Id, Selected.Id));

    public Task<IActionResult> OnGetAsync(long? id, CancellationToken ct) => ShowAsync(id, ct);

    public async Task<IActionResult> OnPostCreateAsync(long? id, CreateInput newFolder, long? ownerId, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var created = await organization.CreateFolderAsync(newFolder.Name, newFolder.ParentId, ownerId, Actor, ct);
                Tell("notice.folder-created", newFolder.Name?.Trim());
                return RedirectToPage(new { id = created });
            }
            catch (UserError error)
            {
                Error(error);
            }
        }
        NewFolder = newFolder;
        Create = newFolder.ParentId ?? 0;
        return await ShowAsync(id, ct, ownerId);
    }

    public async Task<IActionResult> OnPostSaveAsync(long id, FolderInput input, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            Tell(await organization.UpdateFolderAsync(id, input.Name, input.ParentId, Actor, ct) ? "notice.folder-saved" : "notice.no-changes");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    /// <summary>Drag and drop in the tree: moves one folder under another, or into the root.</summary>
    public async Task<IActionResult> OnPostMoveAsync(long? id, long moveId, long? parentId, CancellationToken ct)
    {
        try
        {
            if (await organization.MoveFolderAsync(moveId, parentId, Actor, ct))
            {
                var after = await Organization.LoadAsync(db, [], ct);
                Tell("notice.folder-moved", after.Folder(moveId)?.Name, after.Path(parentId, Ui));
            }
            else
            {
                Tell("notice.no-changes");
            }
        }
        catch (UserError error)
        {
            Warn(error.Text);
        }
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostOwnerAsync(long id, long? ownerId, CancellationToken ct)
    {
        try
        {
            Tell(await organization.SetFolderOwnerAsync(id, ownerId, Actor, ct) ? "notice.folder-owner-saved" : "notice.no-changes");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    /// <summary>Removes explicit owners in this folder's subtree so the items inherit from their folder again.</summary>
    public async Task<IActionResult> OnPostInheritAsync(long id, long[] ids, bool redundant, CancellationToken ct)
    {
        try
        {
            var organizationNow = await Organization.LoadAsync(db, [], ct);
            if (organizationNow.Folder(id) is null)
                return NotFound();
            var candidates = await Assignments(organizationNow, id, ct);
            var chosen = redundant
                ? candidates.Where(c => c.Redundant).Select(c => c.GroupId).Take(TableLimit).ToArray()
                : ids.Where(candidates.Select(c => c.GroupId).ToHashSet().Contains).ToArray();
            var changed = await organization.SetGroupOwnersAsync(chosen, null, Actor, ct);
            Tell("notice.folder-inherit", changed);
        }
        catch (UserError error)
        {
            Warn(error.Text);
        }
        return RedirectToPage(new { id });
    }

    /// <summary>Asked for while the schedule is edited: its next dates and what saving would start. Saves nothing.</summary>
    public async Task<IActionResult> OnPostSchedulePreviewAsync(long id, ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        ModelState.Clear();
        return Partial("_SchedulePreview", await SchedulePreview.ForAsync(forecasts, schedule, null, id, confirmStarts, ct));
    }

    public async Task<IActionResult> OnPostScheduleAsync(long id, ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        ScheduleRule? rule = null;
        if (schedule.Override && !schedule.TryRule(out rule, out var error))
        {
            Error(error!);
            return await ShowAsync(id, ct, posted: schedule, preview: await SchedulePreview.ForAsync(forecasts, schedule, null, id, confirmStarts, ct));
        }
        var preview = await SchedulePreview.ForAsync(forecasts, schedule, null, id, confirmStarts, ct);
        if (preview.NeedsConsent)
        {
            Error("err.schedule-starts", preview.Forecast!.Starts);
            return await ShowAsync(id, ct, posted: schedule, preview: preview);
        }
        try
        {
            Tell(await organization.SetFolderScheduleAsync(id, rule, Actor, ct) ? "notice.folder-schedule-saved" : "notice.no-changes");
            return RedirectToPage(new { id });
        }
        catch (UserError userError)
        {
            Error(userError);
            return await ShowAsync(id, ct);
        }
    }

    /// <summary>Ignores the folder for a reason, or reviews its items again.</summary>
    public async Task<IActionResult> OnPostIgnoreAsync(long id, bool ignore, string? ignoreReason, CancellationToken ct)
    {
        try
        {
            var reason = AdminInput.Optional(ignoreReason);
            if (ignore && reason is null)
                throw new UserError("err.ignore-reason");
            Tell(!await organization.SetFolderIgnoredAsync(id, ignore ? reason : null, Actor, ct) ? "notice.no-changes"
                : ignore ? "notice.folder-ignored" : "notice.folder-unignored");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    public async Task<IActionResult> OnPostChangesAsync(long id, ChangePolicy? changePolicy, CancellationToken ct)
    {
        try
        {
            Tell(await organization.SetFolderChangePolicyAsync(id, changePolicy, Actor, ct) ? "notice.folder-changes-saved" : "notice.no-changes");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id, bool? keep, CancellationToken ct)
    {
        try
        {
            var removal = await organization.DeleteFolderAsync(id, Actor, ct, keep);
            var organizationAfter = await Organization.LoadAsync(db, [], ct);
            Tell(removal.Released > 0 ? "notice.folder-deleted-released" : "notice.folder-deleted", removal.Name, removal.Groups, removal.Folders,
                organizationAfter.Path(removal.ParentId, Ui), removal.Released);
            return RedirectToPage(new { id = removal.ParentId });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long? id, CancellationToken ct, long? createOwner = null, ScheduleInput? posted = null,
        SchedulePreview? preview = null)
    {
        if (OwnerQuery?.Length > 200)
        {
            Error("err.owner-search");
            OwnerQuery = null;
        }
        var explicitOwners = await db.GroupSettings.AsNoTracking().Where(s => s.OwnerId != null).Select(s => s.OwnerId).Distinct().ToArrayAsync(ct);
        Organization = await Organization.LoadAsync(db, explicitOwners.Append(createOwner), ct);
        Selected = Organization.Folder(id);
        if (id is not null && Selected is null)
            return NotFound();
        FallbackEmail = await db.Settings.AsNoTracking().Select(s => s.FallbackEmail).SingleOrDefaultAsync(ct) ?? "";
        var choices = await Organization.PickAsync(db, OwnerQuery, ct);

        Owner = Selected is { } folder ? Organization.Owner(folder.OwnerId, folder.ParentId) : new Ownership(null, null, null);
        Picker = new OwnerPicker(Selected?.OwnerId, Selected?.OwnerId is null ? null : Owner.User, choices, AllowNone: false);
        if (Selected is not null)
        {
            Input = new FolderInput { Name = Selected.Name, ParentId = Selected.ParentId };
            PlacedGroups = await db.GroupSettings.CountAsync(g => g.FolderId == Selected.Id, ct);
            RulePlaced = await db.GroupSettings.CountAsync(g => g.FolderId == Selected.Id && g.FolderRuleId != null, ct);
            Rules = await db.FolderRules.AsNoTracking().Where(r => r.FolderId == Selected.Id).OrderBy(r => r.Position).ToArrayAsync(ct);
            var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
            var folders = Organization.Folders.ToDictionary(f => f.Id);
            var (inheritedSchedule, scheduleFolder) = FolderInheritance.Schedule(folders, Selected.ParentId);
            ScheduleFolder = Organization.Folder(scheduleFolder);
            Schedule = ScheduleInput.From(ScheduleRule.Read(Selected.ScheduleJson ?? inheritedSchedule ?? settings.ScheduleJson), Selected.ScheduleJson is not null);
            var saved = await SchedulePreview.ForAsync(forecasts, Schedule, null, Selected.Id, null, ct);
            Upcoming = saved.Forecast;
            Preview = preview ?? saved;
            Schedule = posted ?? Schedule;
            var (inheritedPolicy, policyFolder) = FolderInheritance.Policy(folders, Selected.ParentId);
            InheritedPolicy = inheritedPolicy ?? settings.ChangePolicy;
            PolicyFolder = Organization.Folder(policyFolder);
        }

        if (Create is { } createParent && (createParent == 0 || Organization.Folder(createParent) is not null))
        {
            var parent = createParent == 0 ? (long?)null : createParent;
            NewFolder.ParentId = parent;
            var inherited = createOwner is { } chosen ? new Ownership(chosen, Organization.Owner(chosen, null).User, null) : Organization.Owner(null, parent);
            CreatePicker = new OwnerPicker(inherited.UserId, inherited.User, choices, AllowNone: false, Id: "create-owner-id", Label: "folders.owner");
        }
        else
        {
            Create = null;
            CreatePicker = new OwnerPicker(null, null, choices, AllowNone: false, Id: "create-owner-id", Label: "folders.owner");
        }

        var groups = await AdminQueries.Groups(db).Where(g => !g.Group.Missing && !g.Group.Foreign)
            .Select(g => new { g.Group.Id, FolderId = g.Setting == null ? null : g.Setting.FolderId }).ToArrayAsync(ct);
        // An Entra copy has no row of its own in the list of accounts, so it does not count either.
        var accounts = await AdminQueries.Accounts(db).Where(a => !a.Group.Missing && !a.Group.Foreign && a.LinkedToId == null)
            .Select(a => new { a.Group.Id, FolderId = a.Setting == null ? null : a.Setting.FolderId }).ToArrayAsync(ct);
        var counts = groups.Concat(accounts).GroupBy(g => g.FolderId ?? 0).ToDictionary(g => g.Key, g => g.Count());
        Tree = new FolderTree(Organization.Folders.ToLookup(f => f.ParentId ?? 0), counts, 0, id, Organization);
        Insights = await InsightsAsync(groups.Select(g => (g.Id, g.FolderId)).ToArray(), accounts.Select(a => (a.Id, a.FolderId)).ToArray(), ct);
        var changes = Acre.Administration.ChangeHistory.Query(db);
        if (Selected is { } current)
            changes = Acre.Administration.ChangeHistory.InFolders(changes,
                Organization.Folders.Where(f => Organization.IsDescendantOrSelf(f.Id, current.Id)).Select(f => f.Id).ToArray());
        Changes = await Acre.Administration.ChangeHistory.Newest(changes).Take(10).ToArrayAsync(ct);
        return Page();
    }

    private async Task<FolderInsights> InsightsAsync((long Id, long? FolderId)[] groups, (long Id, long? FolderId)[] accounts, CancellationToken ct)
    {
        var subtree = Selected is { } folder
            ? Organization.Folders.Where(f => Organization.IsDescendantOrSelf(f.Id, folder.Id)).Select(f => f.Id).ToHashSet()
            : Organization.Folders.Select(f => f.Id).ToHashSet();
        var inSubtree = Selected is null ? groups : groups.Where(g => g.FolderId is { } f && subtree.Contains(f)).ToArray();
        var ids = inSubtree.Select(g => g.Id).ToArray();
        var direct = groups.Concat(accounts).Count(i => i.FolderId == Selected?.Id);
        var members = await db.Edges.AsNoTracking().Where(e => ids.Contains(e.GroupId)).Select(e => e.MemberId).Distinct().CountAsync(ct);

        var accountIds = accounts.Where(a => Selected is null || (a.FolderId is { } f && subtree.Contains(f))).Select(a => a.Id).ToArray();
        var ignored = Organization.Ignored();
        var unownedAccounts = AdminQueries.Unowned(AdminQueries.ReviewedAccounts(db, ignored), Organization.WithInheritedOwner(), ignored);
        if (Selected is not null)
            unownedAccounts = unownedAccounts.Where(a => a.Setting != null && a.Setting.FolderId != null && subtree.Contains(a.Setting.FolderId.Value));
        long[] reviewed = [.. ids, .. accountIds];
        var reviews = db.Reviews.AsNoTracking().Where(r => reviewed.Contains(r.GroupId));
        var open = await reviews.CountAsync(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked, ct);
        var overdue = await reviews.CountAsync(r => (r.State == ReviewState.Open || r.State == ReviewState.Blocked) && r.Overdue, ct);
        var issues = await reviews.CountAsync(r => r.State == ReviewState.IssueReported && r.ResolutionNote == null, ct);
        var lastClosed = await reviews.Where(r => r.State == ReviewState.Approved || r.State == ReviewState.IssueReported)
            .MaxAsync(r => r.ClosedAt, ct);

        var settings = await db.GroupSettings.AsNoTracking().Where(s => ids.Contains(s.GroupId))
            .Select(s => new { s.GroupId, s.OwnerId, s.FolderId }).ToDictionaryAsync(s => s.GroupId, ct);
        var unowned = ids.Count(g => settings.GetValueOrDefault(g) is not { } s
            || (Organization.Owner(s.OwnerId, s.FolderId).UserId is null && Organization.Ignoring(s.FolderId) is null));
        var foldersWithoutOwner = Organization.Folders.Where(f => subtree.Contains(f.Id) && f.OwnerId is null && Organization.Ignoring(f.Id) is null).ToArray();
        var incomplete = await db.Objects.AsNoTracking().CountAsync(o => ids.Contains(o.Id) && !o.CoverageComplete, ct);

        FolderInsights insights = new()
        {
            Subfolders = Organization.Folders.Count(f => f.ParentId == Selected?.Id),
            AllFolders = subtree.Count - (Selected is null ? 0 : 1),
            DirectItems = direct,
            SubtreeGroups = ids.Length,
            Accounts = accountIds.Length,
            Members = members,
            OpenReviews = open,
            OverdueReviews = overdue,
            Issues = issues,
            LastClosed = lastClosed,
            Unowned = unowned,
            UnplacedGroups = groups.Count(g => g.FolderId is null),
            UnplacedAccounts = accounts.Count(a => a.FolderId is null),
            UnownedAccounts = await unownedAccounts.CountAsync(ct),
            Incomplete = incomplete,
            FoldersWithoutOwner = foldersWithoutOwner
        };
        if (Selected is { } current)
        {
            var assignments = await Assignments(Organization, current.Id, ct);
            insights.Exceptions = assignments.Where(a => !a.Redundant).ToArray();
            insights.Redundant = assignments.Count(a => a.Redundant);
        }
        else
        {
            var unplaced = await AdminQueries.Groups(db)
                .Where(g => !g.Group.Missing && !g.Group.Foreign && (g.Setting == null || g.Setting.FolderId == null))
                .OrderBy(g => g.Group.Name).ThenBy(g => g.Group.Id).Take(10)
                .Select(g => new { g.Group.Id, g.Group.Name, Source = g.Source.Name, g.Source.Kind }).ToArrayAsync(ct);
            insights.Unplaced = unplaced.Select(g => new GroupLine(g.Id, g.Name, g.Source, g.Kind)).ToArray();
        }
        return insights;
    }

    /// <summary>
    /// Explicit owners of groups and accounts in the folder's subtree, compared with the owner the item would inherit from its folder.
    /// The same person in both places is redundant, not an exception.
    /// </summary>
    private async Task<OwnerException[]> Assignments(Organization tree, long folderId, CancellationToken ct)
    {
        var subtree = tree.Folders.Where(f => tree.IsDescendantOrSelf(f.Id, folderId)).Select(f => f.Id).ToArray();
        var rows = await AdminQueries.Groups(db).Concat(AdminQueries.Accounts(db))
            .Where(g => !g.Group.Missing && !g.Group.Foreign && g.Setting != null && g.Setting.OwnerId != null
                && g.Setting.FolderId != null && subtree.Contains(g.Setting.FolderId.Value))
            .Select(g => new { g.Group.Id, g.Group.Name, Source = g.Source.Name, g.Source.Kind, Account = g.Group.Kind == ObjectKind.User, g.Setting!.OwnerId, g.Setting.FolderId })
            .ToArrayAsync(ct);
        return rows.Select(r =>
            {
                var inherited = tree.Owner(null, r.FolderId);
                return new OwnerException(new GroupLine(r.Id, r.Name, r.Source, r.Kind, r.Account), r.FolderId!.Value,
                    tree.Owner(r.OwnerId, null), inherited, inherited.UserId == r.OwnerId);
            })
            .OrderBy(r => r.Group.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.GroupId).ToArray();
    }

    public sealed class FolderInput
    {
        [Required(ErrorMessage = "val.required"), StringLength(200, ErrorMessage = "val.length"), Display(Name = "field.name")] public string? Name { get; set; }
        public long? ParentId { get; set; }
    }

    public sealed class CreateInput
    {
        [Required(ErrorMessage = "val.required"), StringLength(200, ErrorMessage = "val.length"), Display(Name = "field.name")] public string? Name { get; set; }
        public long? ParentId { get; set; }
    }
}

public sealed record GroupLine(long Id, string Name, string Source, DirectoryKind Kind, bool Account = false);

public sealed record OwnerException(GroupLine Group, long FolderId, Ownership Explicit, Ownership Inherited, bool Redundant)
{
    public long GroupId => Group.Id;
}

public sealed class FolderInsights
{
    public int Subfolders { get; init; }
    public int AllFolders { get; init; }
    /// <summary>Groups and accounts directly in the folder, or directly in the root.</summary>
    public int DirectItems { get; init; }
    public int SubtreeGroups { get; init; }
    /// <summary>Everything that is reviewed in the folder and below it: groups and accounts.</summary>
    public int Items => SubtreeGroups + Accounts;
    /// <summary>Accounts in the folder and below it.</summary>
    public int Accounts { get; init; }
    public int Members { get; init; }
    public int OpenReviews { get; init; }
    public int OverdueReviews { get; init; }
    public int Issues { get; init; }
    public DateTimeOffset? LastClosed { get; init; }
    public int Unowned { get; init; }
    public int UnownedAccounts { get; init; }
    public int UnplacedGroups { get; init; }
    public int UnplacedAccounts { get; init; }
    public int Incomplete { get; init; }
    public Folder[] FoldersWithoutOwner { get; init; } = [];
    public OwnerException[] Exceptions { get; set; } = [];
    public int Redundant { get; set; }
    public GroupLine[] Unplaced { get; set; } = [];
}

public sealed record FolderTree(ILookup<long, Folder> Children, IReadOnlyDictionary<long, int> Counts, long ParentId, long? SelectedId, Organization Organization)
{
    /// <summary>Route values that open the create dialog for a parent on the page of the selected folder.</summary>
    public Dictionary<string, string> Route(long create)
    {
        var values = new Dictionary<string, string> { ["create"] = create.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (SelectedId is { } id)
            values["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return values;
    }
}
