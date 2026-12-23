using Acre.Administration;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Organization;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>What one owner is responsible for, and handing all of it over to someone else.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class OwnerModel(AcreDb db, OrganizationService organization) : AdminPage
{
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public long Id { get; private set; }
    public OwnerChoice? Person { get; private set; }
    /// <summary>What the last sync read about the person's account.</summary>
    public AccountFacts? Account { get; private set; }
    public OwnerShare Share { get; private set; } = null!;
    public Organization Organization { get; private set; } = null!;
    public OwnedGroup[] Rows { get; private set; } = [];
    public bool HasNext { get; private set; }
    public OwnerChoice[] Choices { get; private set; } = [];
    /// <summary>For each assigned folder, how many groups inherit this owner through it.</summary>
    public IReadOnlyDictionary<long, int> InheritedThrough { get; private set; } = new Dictionary<long, int>();

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public async Task<IActionResult> OnPostReassignAsync(long id, long? ownerId, bool clear, CancellationToken ct)
    {
        try
        {
            if (!clear && ownerId is null)
                throw new UserError("err.bulk-owner");
            var (groups, folders) = await organization.ReassignOwnerAsync(id, clear ? null : ownerId, Actor, ct);
            if (groups + folders == 0)
            {
                Tell("notice.no-changes");
                return RedirectToPage(new { id });
            }
            Tell(clear ? "notice.owner-cleared" : "notice.owner-reassigned", groups, folders);
            return clear ? RedirectToPage("Owners") : RedirectToPage(new { id = ownerId });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long id, CancellationToken ct)
    {
        P = AdminInput.Page(P);
        Id = id;
        var index = await OwnerIndex.LoadAsync(db, ct);
        Person = await Organization.People(db).SingleOrDefaultAsync(p => p.Id == id, ct);
        Account = await (from user in db.Objects.AsNoTracking()
                         join source in db.Sources on user.SourceId equals source.Id
                         where user.Id == id && user.Kind == ObjectKind.User
                         select new AccountFacts(source.Kind, user.Login, user.Enabled, user.Missing, user.LastSignInAt,
                             source.SignInsReadAt != null, user.AccountCreatedAt, user.AccountExpiresAt, null, false, null)).SingleOrDefaultAsync(ct);
        if (index.Find(id) is { } share)
            Share = share;
        else if (Person is not null && Person.Kind == ObjectKind.User)
            Share = new OwnerShare(id, Person, [], []);
        else
            return NotFound();

        Organization = await Organization.LoadAsync(db, [], ct);
        InheritedThrough = Share.Groups.Where(g => g.FromFolderId is not null).GroupBy(g => g.FromFolderId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        var rows = Share.Groups.Skip((P - 1) * Size).Take(Size + 1).ToArray();
        HasNext = rows.Length > Size;
        Rows = HasNext ? rows[..Size] : rows;
        if (Share.Direct + Share.DirectAccounts + Share.Folders.Count > 0)
            Choices = (await Organization.PickAsync(db, null, ct)).Where(p => p.Id != id).ToArray();
        return Page();
    }
}
