using Acre.Data;
using Acre.Infrastructure;
using Acre.Organization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class GroupsModel(AcreDb db, OrganizationService organization) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public long? FolderId { get; set; }
    [BindProperty(SupportsGet = true)] public long? SourceId { get; set; }
    [BindProperty(SupportsGet = true)] public bool Unowned { get; set; }
    [BindProperty(SupportsGet = true)] public bool IncludeRemoved { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public Organization Organization { get; private set; } = null!;
    public GroupRow[] Rows { get; private set; } = [];
    public SourceInfo[] Sources { get; private set; } = [];
    public bool HasNext { get; private set; }
    /// <summary>The first eligible owners for the bulk picker without script; with script it searches.</summary>
    public OwnerChoice[] OwnerChoices { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => ModelState.IsValid ? await ShowAsync(ct) : BadRequest();

    /// <summary>Sets or clears the explicit owner of the selected groups, then returns to the same filtered page.</summary>
    public async Task<IActionResult> OnPostOwnerAsync(long[] ids, long? ownerId, bool clear, CancellationToken ct)
    {
        if (Q?.Length > 200 || ModelState.ErrorCount > 0)
            return BadRequest();
        try
        {
            if (!clear && ownerId is null)
                throw new UserError("err.bulk-owner");
            var changed = await organization.SetGroupOwnersAsync(ids, clear ? null : ownerId, Actor, ct);
            Tell(changed == 0 ? "notice.no-changes" : clear ? "notice.bulk-owner-cleared" : "notice.bulk-owner-saved", changed);
            return RedirectToPage(RouteValues());
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    public object RouteValues() => new
    {
        q = Q, folderId = FolderId, sourceId = SourceId, unowned = Unowned ? true : (bool?)null,
        includeRemoved = IncludeRemoved ? true : (bool?)null, p = P > 1 ? P : (int?)null
    };

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        if (Q?.Length > 200)
            return BadRequest();

        P = AdminInput.Page(P);
        var groups = AdminQueries.Groups(db);
        if (!IncludeRemoved)
            groups = groups.Where(g => !g.Group.Missing && !g.Group.Foreign);
        if (AdminInput.Optional(Q) is { } search)
        {
            var pattern = AdminInput.SearchPattern(search);
            groups = groups.Where(g => EF.Functions.ILike(g.Group.Name, pattern) || EF.Functions.ILike(g.Group.ExternalId, pattern));
        }
        if (SourceId is { } source)
            groups = groups.Where(g => g.Source.Id == source);
        if (FolderId is { } folder)
            groups = folder == 0
                ? groups.Where(g => g.Setting == null || g.Setting.FolderId == null)
                : groups.Where(g => g.Setting != null && g.Setting.FolderId == folder);
        if (Unowned)
        {
            var organization = await Organization.LoadAsync(db, [], ct);
            groups = AdminQueries.Unowned(groups, organization.WithInheritedOwner());
        }

        var rows = await groups.OrderBy(g => g.Group.Name).ThenBy(g => g.Group.Id)
            .Skip((P - 1) * AdminInput.PageSize).Take(AdminInput.PageSize + 1).ToArrayAsync(ct);
        HasNext = rows.Length > AdminInput.PageSize;
        Rows = HasNext ? rows[..AdminInput.PageSize] : rows;
        Organization = await Organization.LoadAsync(db, Rows.Select(g => g.Setting?.OwnerId), ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new SourceInfo
            {
                Id = s.Id, Name = s.Name, Kind = s.Kind, Enabled = s.Enabled, LastSuccessAt = s.LastSuccessAt
            }).ToArrayAsync(ct);
        if (Rows.Length > 0)
            OwnerChoices = await Organization.PickAsync(db, null, ct);
        return Page();
    }
}
