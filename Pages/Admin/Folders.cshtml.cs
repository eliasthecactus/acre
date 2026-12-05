using System.ComponentModel.DataAnnotations;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Organization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class FoldersModel(AcreDb db, OrganizationService organization) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? OwnerQuery { get; set; }
    [BindProperty(SupportsGet = true)] public long? Under { get; set; }
    public FolderInput Input { get; private set; } = null!;
    public Folder? Selected { get; private set; }
    public Organization Organization { get; private set; } = null!;
    public OwnerPicker? Picker { get; private set; }
    public Ownership? Owner { get; private set; }
    public FolderTree Tree { get; private set; } = null!;
    /// <summary>All groups placed directly in the selected folder, removed ones included: they move when it is deleted.</summary>
    public int PlacedGroups { get; private set; }
    public IEnumerable<Folder> ValidParents => Organization.Folders.Where(f => Selected is null || !Organization.IsDescendantOrSelf(f.Id, Selected.Id));

    public Task<IActionResult> OnGetAsync(long? id, CancellationToken ct) => ShowAsync(id, ct);

    public async Task<IActionResult> OnPostSaveAsync(long? id, FolderInput input, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            id = await organization.SaveFolderAsync(id, input.Name, input.ParentId, Actor, ct);
            Tell("notice.folder-saved");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    public async Task<IActionResult> OnPostOwnerAsync(long id, long? ownerId, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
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

    public async Task<IActionResult> OnPostDeleteAsync(long id, CancellationToken ct)
    {
        try
        {
            var removal = await organization.DeleteFolderAsync(id, Actor, ct);
            var organizationAfter = await Organization.LoadAsync(db, [], ct);
            Tell("notice.folder-deleted", removal.Name, removal.Groups, removal.Folders, organizationAfter.Path(removal.ParentId, Ui));
            return RedirectToPage(new { id = removal.ParentId });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long? id, CancellationToken ct)
    {
        if (OwnerQuery?.Length > 200)
        {
            Error("err.owner-search");
            OwnerQuery = null;
        }
        Organization = await Organization.LoadAsync(db, [], ct);
        Selected = Organization.Folder(id);
        if (id is not null && Selected is null)
            return NotFound();
        Input = new FolderInput { Name = Selected?.Name, ParentId = Selected is null ? Under : Selected.ParentId };
        if (Selected is { } folder)
        {
            Owner = Organization.Owner(folder.OwnerId, folder.ParentId);
            Picker = new OwnerPicker(folder.OwnerId, folder.OwnerId is null ? null : Owner.User,
                await Organization.PickAsync(db, OwnerQuery, ct));
            PlacedGroups = await db.GroupSettings.CountAsync(g => g.FolderId == folder.Id, ct);
        }

        var counts = await AdminQueries.Groups(db).Where(g => !g.Group.Missing && !g.Group.Foreign)
            .GroupBy(g => (g.Setting == null ? null : g.Setting.FolderId) ?? 0L)
            .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, ct);
        var children = Organization.Folders.ToLookup(f => f.ParentId ?? 0);
        Tree = new FolderTree(children, counts, 0, id);
        return Page();
    }

    public sealed class FolderInput
    {
        [Required(ErrorMessage = "val.required"), StringLength(200, ErrorMessage = "val.length"), Display(Name = "field.name")] public string? Name { get; set; }
        public long? ParentId { get; set; }
    }
}

public sealed record FolderTree(ILookup<long, Folder> Children, IReadOnlyDictionary<long, int> Counts, long ParentId, long? SelectedId);
