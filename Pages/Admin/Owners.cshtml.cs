using Acre.Administration;
using Acre.Data;
using Microsoft.AspNetCore.Mvc;

namespace Acre.Pages.Admin;

/// <summary>Everyone who owns groups, with what they own and whether their reviews can reach them.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class OwnersModel(AcreDb db) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public bool Problems { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public OwnerIndex Index { get; private set; } = null!;
    public OwnerShare[] Rows { get; private set; } = [];
    public bool HasNext { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || Q?.Length > 200)
            return BadRequest();
        P = AdminInput.Page(P);
        Index = await OwnerIndex.LoadAsync(db, ct);
        IEnumerable<OwnerShare> owners = Index.Owners;
        if (AdminInput.Optional(Q) is { } search)
            owners = owners.Where(o => o.Person is { } person && (Contains(person.Name, search) || Contains(person.Address, search) || Contains(person.Source, search)));
        if (Problems)
            owners = owners.Where(o => o.Problem is not null);
        var rows = owners.Skip((P - 1) * Size).Take(Size + 1).ToArray();
        HasNext = rows.Length > Size;
        Rows = HasNext ? rows[..Size] : rows;
        return Page();
    }

    private static bool Contains(string? value, string search) => value?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true;
}
