using Acre.Administration;
using System.Globalization;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Organization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>A review item in the list, with the figures it can be sorted by.</summary>
public sealed class GroupListRow
{
    public required GroupRow Row { get; init; }
    public int Members { get; init; }
    /// <summary>When an owner last decided a review of it.</summary>
    public DateTimeOffset? LastReviewAt { get; init; }
    public bool Open { get; init; }
    public bool Overdue { get; init; }
}

[Requires(ConsoleRole.Maintainer)]
public sealed class GroupsModel(AcreDb db, OrganizationService organization, AuditLog audit, TimeProvider clock) : AdminPage
{
    internal const string ViewPage = "groups";
    public static readonly string[] Types = ["group", Facets.Role, Facets.Class, Facets.Folder, Facets.Secret, Facets.Permission];
    public static readonly string[] Assignments = ["direct", "inherited", "none"];
    public static readonly string[] ReviewFilters = ["open", "overdue", "never", "older", "ignored"];
    public static readonly string[] Sorts = ["name", "-name", "members", "-members", "reviewed", "-reviewed"];

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public long? FolderId { get; set; }
    [BindProperty(SupportsGet = true)] public bool Sub { get; set; }
    [BindProperty(SupportsGet = true)] public long? SourceId { get; set; }
    [BindProperty(SupportsGet = true)] public DirectoryKind? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public string? Type { get; set; }
    [BindProperty(SupportsGet = true)] public long? OwnerId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Assignment { get; set; }
    /// <summary>Kept for links from the dashboard: the same as <see cref="Assignment"/> "none".</summary>
    [BindProperty(SupportsGet = true)] public bool Unowned { get; set; }
    [BindProperty(SupportsGet = true)] public string? Review { get; set; }
    [BindProperty(SupportsGet = true)] public int? Days { get; set; }
    [BindProperty(SupportsGet = true)] public bool IncludeRemoved { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public Organization Organization { get; private set; } = null!;
    public GroupListRow[] Rows { get; private set; } = [];
    public SourceInfo[] Sources { get; private set; } = [];
    public SavedView[] Views { get; private set; } = [];
    public bool HasNext { get; private set; }
    /// <summary>The first eligible owners for the bulk picker without script; with script it searches.</summary>
    public OwnerChoice[] OwnerChoices { get; private set; } = [];
    public OwnerChoice? FilterOwner { get; private set; }

    public const int DefaultDays = 365;
    public int DaysOrDefault => Days is >= 1 and <= 3650 ? Days.Value : DefaultDays;
    public string SortOrDefault => Sort is { } sort && Sorts.Contains(sort) ? sort : "name";
    public string SortKey => SortOrDefault.TrimStart('-');
    public bool Descending => SortOrDefault.StartsWith('-');

    public bool Filtered => Q is not null || FolderId is not null || SourceId is not null || Kind is not null || Type is not null ||
        OwnerId is not null || Assignment is not null || Unowned || Review is not null || IncludeRemoved;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => Valid() ? await ShowAsync(ct) : BadRequest();

    /// <summary>Sets or clears the explicit owner of the selected groups, then returns to the same filtered page.</summary>
    public async Task<IActionResult> OnPostOwnerAsync(long[] ids, [FromForm(Name = "bulkOwnerId")] long? ownerId, bool clear, CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        try
        {
            if (!clear && ownerId is null)
                throw new UserError("err.bulk-owner");
            var changed = await organization.SetGroupOwnersAsync(ids, clear ? null : ownerId, Actor, ct);
            Tell(changed == 0 ? "notice.no-changes" : clear ? "notice.bulk-owner-cleared" : "notice.bulk-owner-saved", changed);
            return RedirectToPage(Route(withPage: true));
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    /// <summary>Places the selected groups in a folder; 0 is the root. Named apart from the folder filter.</summary>
    public async Task<IActionResult> OnPostMoveAsync(long[] ids, long? targetFolderId, CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        try
        {
            if (targetFolderId is null)
                throw new UserError("err.bulk-folder");
            if (targetFolderId == GroupModel.Automatic)
            {
                var released = await organization.ReleaseGroupsAsync(ids, Actor, ct);
                Tell(released == 0 ? "notice.no-changes" : "notice.bulk-released", released);
                return RedirectToPage(Route(withPage: true));
            }
            var target = targetFolderId == 0 ? null : targetFolderId;
            var moved = await organization.MoveGroupsAsync(ids, target, Actor, ct);
            if (moved == 0)
                Tell("notice.no-changes");
            else
                Tell("notice.bulk-moved", moved, (await Organization.LoadAsync(db, [], ct)).Path(target, Ui));
            return RedirectToPage(Route(withPage: true));
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    /// <summary>Saves the current filters and sorting under a name; a view of the same name is replaced.</summary>
    public async Task<IActionResult> OnPostSaveViewAsync(string? viewName, CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        var name = AdminInput.Optional(viewName);
        var query = QueryString(Route(withPage: false));
        try
        {
            if (name is null || name.Length > SavedView.NameLength)
                throw new UserError("err.view-name");
            if (query.Length == 0)
                throw new UserError("err.view-empty");
            if (query.Length > SavedView.QueryLength)
                throw new UserError("err.view-long");
            await using (var tx = await db.WriteAsync(ct))
            {
                var view = await db.SavedViews.SingleOrDefaultAsync(v => v.Page == ViewPage && v.Name == name, ct);
                if (view is null)
                    db.SavedViews.Add(view = new SavedView { Page = ViewPage, Name = name });
                view.Query = query;
                view.CreatedBy = Actor;
                view.CreatedAt = clock.GetUtcNow();
                audit.Record(Actor, "view.save", $"view:{ViewPage}", name);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            Tell("notice.view-saved", name);
            return RedirectToPage(Route(withPage: false));
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    public async Task<IActionResult> OnPostDeleteViewAsync(long viewId, CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        await using (var tx = await db.WriteAsync(ct))
        {
            if (await db.SavedViews.SingleOrDefaultAsync(v => v.Id == viewId && v.Page == ViewPage, ct) is { } view)
            {
                db.SavedViews.Remove(view);
                audit.Record(Actor, "view.delete", $"view:{ViewPage}", view.Name);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                Tell("notice.view-deleted", view.Name);
            }
        }
        return RedirectToPage(Route(withPage: false));
    }

    /// <summary>The filters, sorting and page size as query values; defaults are left out so links stay short.</summary>
    public Dictionary<string, string?> Route(bool withPage)
    {
        static string? On(bool value) => value ? "true" : null;
        static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);
        var assignment = Unowned ? "none" : Assignment;
        return new Dictionary<string, string?>
        {
            ["q"] = Q, ["type"] = Type, ["kind"] = Kind?.ToString(), ["sourceId"] = Number(SourceId),
            ["folderId"] = Number(FolderId), ["sub"] = FolderId is not null ? On(Sub) : null,
            ["ownerId"] = Number(OwnerId), ["assignment"] = assignment,
            ["review"] = Review, ["days"] = Review == "older" ? Number(DaysOrDefault) : null,
            ["includeRemoved"] = On(IncludeRemoved), ["sort"] = SortOrDefault == "name" ? null : SortOrDefault,
            ["p"] = withPage && P > 1 ? Number(P) : null, ["size"] = Number(SizeRoute)
        };
    }

    /// <summary>The link to sort by a column: the first click sorts ascending, the next one descending.</summary>
    public string SortLink(string column)
    {
        var route = Route(withPage: false);
        route["sort"] = SortOrDefault == column ? "-" + column : column == "name" ? null : column;
        route.Remove("p");
        return Url.Page("Groups")! + "?" + QueryString(route);
    }

    public static string QueryString(IReadOnlyDictionary<string, string?> values) =>
        string.Join('&', values.Where(v => !string.IsNullOrEmpty(v.Value))
            .Select(v => Uri.EscapeDataString(v.Key) + "=" + Uri.EscapeDataString(v.Value!)));

    private bool Valid() =>
        ModelState.ErrorCount == 0 && Q is not { Length: > 200 } &&
        (Type is null || Types.Contains(Type)) && (Assignment is null || Assignments.Contains(Assignment)) &&
        (Review is null || ReviewFilters.Contains(Review)) && (Kind is null || Enum.IsDefined(Kind.Value));

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        P = AdminInput.Page(P);
        var all = await Organization.LoadAsync(db, [OwnerId], ct);
        var page = await Matching(all).Skip((P - 1) * Size).Take(Size + 1).ToArrayAsync(ct);
        HasNext = page.Length > Size;
        Rows = HasNext ? page[..Size] : page;
        Organization = await Organization.LoadAsync(db, Rows.Select(g => g.Row.Setting?.OwnerId).Append(OwnerId), ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new SourceInfo
            {
                Id = s.Id, Name = s.Name, Kind = s.Kind, Enabled = s.Enabled, LastSuccessAt = s.LastSuccessAt
            }).ToArrayAsync(ct);
        Views = await db.SavedViews.AsNoTracking().Where(v => v.Page == ViewPage).OrderBy(v => v.Name).ToArrayAsync(ct);
        if (OwnerId is { } owner)
            FilterOwner = await Organization.People(db).SingleOrDefaultAsync(p => p.Id == owner, ct);
        if (Rows.Length > 0)
            OwnerChoices = await Organization.PickAsync(db, null, ct);
        return Page();
    }

    /// <summary>The filtered and sorted items, before paging.</summary>
    internal IQueryable<GroupListRow> Matching(Organization all)
    {
        var rows = Filter(Query(), all);
        var sorted = SortOrDefault switch
        {
            "-name" => rows.OrderByDescending(r => r.Row.Group.Name),
            "members" => rows.OrderBy(r => r.Members).ThenBy(r => r.Row.Group.Name),
            "-members" => rows.OrderByDescending(r => r.Members).ThenBy(r => r.Row.Group.Name),
            // Never reviewed counts as the oldest review.
            "reviewed" => rows.OrderBy(r => r.LastReviewAt != null).ThenBy(r => r.LastReviewAt).ThenBy(r => r.Row.Group.Name),
            "-reviewed" => rows.OrderBy(r => r.LastReviewAt == null).ThenByDescending(r => r.LastReviewAt).ThenBy(r => r.Row.Group.Name),
            _ => rows.OrderBy(r => r.Row.Group.Name)
        };
        return sorted.ThenBy(r => r.Row.Group.Id);
    }

    private IQueryable<GroupListRow> Query() =>
        from row in AdminQueries.Groups(db)
        select new GroupListRow
        {
            Row = row,
            Members = db.Edges.Count(e => e.GroupId == row.Group.Id),
            LastReviewAt = row.Setting == null ? null : row.Setting.LastReviewedAt,
            Open = db.Reviews.Any(r => r.GroupId == row.Group.Id && r.ClosedAt == null),
            Overdue = db.Reviews.Any(r => r.GroupId == row.Group.Id && r.ClosedAt == null && r.Overdue)
        };

    private IQueryable<GroupListRow> Filter(IQueryable<GroupListRow> rows, Organization all)
    {
        if (!IncludeRemoved)
            rows = rows.Where(r => !r.Row.Group.Missing && !r.Row.Group.Foreign);
        if (AdminInput.Optional(Q) is { } search)
        {
            var pattern = AdminInput.SearchPattern(search);
            rows = rows.Where(r => EF.Functions.ILike(r.Row.Group.Name, pattern) || EF.Functions.ILike(r.Row.Group.ExternalId, pattern));
        }
        if (Type is { } type)
            rows = type == "group"
                ? rows.Where(r => r.Row.Group.Facet == null || r.Row.Group.Facet == Facets.Group)
                : rows.Where(r => r.Row.Group.Facet == type);
        if (Kind is { } kind)
            rows = rows.Where(r => r.Row.Source.Kind == kind);
        if (SourceId is { } source)
            rows = rows.Where(r => r.Row.Source.Id == source);
        if (FolderId is { } folder)
        {
            if (folder == 0 && !Sub)
                rows = rows.Where(r => r.Row.Setting == null || r.Row.Setting.FolderId == null);
            else if (folder != 0)
            {
                var folders = Sub ? all.Folders.Where(f => all.IsDescendantOrSelf(f.Id, folder)).Select(f => f.Id).ToArray() : [folder];
                rows = rows.Where(r => r.Row.Setting != null && r.Row.Setting.FolderId != null && folders.Contains(r.Row.Setting.FolderId.Value));
            }
            // The root with all its subfolders is everything.
        }

        var inherited = all.WithInheritedOwner();
        var ignored = all.Ignored();
        // Ignored items are not waiting for an owner or a review, so the filters that look for gaps leave them out.
        if ((Unowned ? "none" : Assignment) == "none" || Review is "never" or "older")
            rows = rows.Where(r => r.Row.Setting == null || r.Row.Setting.FolderId == null || !ignored.Contains(r.Row.Setting.FolderId.Value));
        // A copy never has a review of its own: that of its AD group covers it.
        if (Review is "never" or "older")
            rows = rows.Where(r => r.Row.LinkedToId == null);
        switch (Unowned ? "none" : Assignment)
        {
            case "direct":
                rows = rows.Where(r => r.Row.LinkedToId == null && r.Row.Setting != null && r.Row.Setting.OwnerId != null);
                break;
            case "inherited":
                rows = rows.Where(r => r.Row.LinkedToId == null && r.Row.Setting != null && r.Row.Setting.OwnerId == null &&
                    r.Row.Setting.FolderId != null && inherited.Contains(r.Row.Setting.FolderId.Value));
                break;
            case "none":
                rows = rows.Where(r => r.Row.LinkedToId == null && (r.Row.Setting == null || (r.Row.Setting.OwnerId == null &&
                    (r.Row.Setting.FolderId == null || !inherited.Contains(r.Row.Setting.FolderId.Value)))));
                break;
        }
        if (OwnerId is { } owner)
        {
            // Directly assigned, or inherited from a folder whose closest owner is this person.
            var from = all.Folders.Where(f => all.Owner(null, f.Id).UserId == owner).Select(f => f.Id).ToArray();
            rows = rows.Where(r => r.Row.LinkedToId == null && r.Row.Setting != null && (r.Row.Setting.OwnerId == owner ||
                (r.Row.Setting.OwnerId == null && r.Row.Setting.FolderId != null && from.Contains(r.Row.Setting.FolderId.Value))));
        }

        var since = clock.GetUtcNow().AddDays(-DaysOrDefault);
        rows = Review switch
        {
            "open" => rows.Where(r => r.Open),
            "overdue" => rows.Where(r => r.Overdue),
            "ignored" => rows.Where(r => r.Row.Setting != null && r.Row.Setting.FolderId != null && ignored.Contains(r.Row.Setting.FolderId.Value)),
            "never" => rows.Where(r => r.LastReviewAt == null),
            "older" => rows.Where(r => r.LastReviewAt == null || r.LastReviewAt < since),
            _ => rows
        };
        return rows;
    }
}
