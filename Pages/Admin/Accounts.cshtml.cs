using System.Globalization;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Organization;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>An account in the list with its reviews.</summary>
public sealed class AccountListRow
{
    public required GroupRow Row { get; init; }
    public DateTimeOffset? LastReviewAt { get; init; }
    public bool Open { get; init; }
    public bool Overdue { get; init; }
    /// <summary>Reported as no longer needed, and neither disabled nor resolved since.</summary>
    public bool Reported { get; init; }
}

/// <summary>The user accounts of all sources. They are reviewed like groups; without an owner the fallback mailbox decides.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class AccountsModel(AcreDb db, OrganizationService organization, AuditLog audit, TimeProvider clock) : AdminPage
{
    public static readonly string[] States = ["enabled", "disabled"];
    public static readonly string[] ReviewFilters = ["open", "overdue", "never", "reported", "ignored"];
    public static readonly string[] Sorts = ["name", "-name", "sign-in", "-sign-in", "reviewed", "-reviewed"];

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public long? SourceId { get; set; }
    /// <summary>0 is the root: accounts in no folder.</summary>
    [BindProperty(SupportsGet = true)] public long? FolderId { get; set; }
    [BindProperty(SupportsGet = true)] public bool Sub { get; set; }
    /// <summary>Reviewed accounts that belong to this owner, directly or through a folder.</summary>
    [BindProperty(SupportsGet = true)] public long? OwnerId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Assignment { get; set; }
    [BindProperty(SupportsGet = true)] public string? State { get; set; }
    [BindProperty(SupportsGet = true)] public string? Review { get; set; }
    /// <summary>Only accounts without a sign-in for this many days.</summary>
    [BindProperty(SupportsGet = true)] public int? Unused { get; set; }
    [BindProperty(SupportsGet = true)] public bool IncludeRemoved { get; set; }
    /// <summary>Also shows Entra copies of AD accounts as rows of their own; a source filter shows them anyway.</summary>
    [BindProperty(SupportsGet = true)] public bool Copies { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public Organization Organization { get; internal set; } = null!;
    public AccountListRow[] Rows { get; private set; } = [];
    public IReadOnlyDictionary<long, IReadOnlySet<long>> Self { get; private set; } = new Dictionary<long, IReadOnlySet<long>>();
    /// <summary>For the AD accounts on the page: their Entra copies, which are not reviewed themselves.</summary>
    public ILookup<long, LinkedGroup> CopiesOf { get; private set; } = Array.Empty<LinkedGroup>().ToLookup(c => c.Id);
    public SourceInfo[] Sources { get; private set; } = [];
    /// <summary>The first eligible owners for the bulk picker without script; with script it searches.</summary>
    public OwnerChoice[] OwnerChoices { get; private set; } = [];
    public OwnerChoice? FilterOwner { get; private set; }
    public bool HasNext { get; private set; }

    public string SortOrDefault => Sort is { } sort && Sorts.Contains(sort) ? sort : "name";
    public string SortKey => SortOrDefault.TrimStart('-');
    public bool Descending => SortOrDefault.StartsWith('-');
    public bool Filtered => Q is not null || SourceId is not null || FolderId is not null || OwnerId is not null || Assignment is not null || State is not null || Review is not null ||
        Unused is not null || IncludeRemoved || Copies;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => Valid() ? await ShowAsync(ct) : BadRequest();

    /// <summary>Sets or clears the explicit owner of the selected accounts, then returns to the same filtered page.</summary>
    public async Task<IActionResult> OnPostOwnerAsync(long[] ids, [FromForm(Name = "bulkOwnerId")] long? ownerId, bool clear, CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        try
        {
            if (!clear && ownerId is null)
                throw new UserError("err.bulk-owner");
            var changed = await organization.SetGroupOwnersAsync(ids, clear ? null : ownerId, Actor, ct);
            Tell(changed == 0 ? "notice.no-changes" : clear ? "notice.accounts-owner-cleared" : "notice.accounts-owner-saved", changed);
            return RedirectToPage(Route(withPage: true));
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    /// <summary>Places the selected accounts in a folder; 0 is the root.</summary>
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
                Tell(released == 0 ? "notice.no-changes" : "notice.accounts-released", released);
            }
            else
            {
                var target = targetFolderId == 0 ? null : targetFolderId;
                var moved = await organization.MoveGroupsAsync(ids, target, Actor, ct);
                if (moved == 0)
                    Tell("notice.no-changes");
                else
                    Tell("notice.accounts-moved", moved, (await Organization.LoadAsync(db, [], ct)).Path(target, Ui));
            }
            return RedirectToPage(Route(withPage: true));
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    /// <summary>The filters, sorting and page size as query values; defaults are left out so links stay short.</summary>
    public Dictionary<string, string?> Route(bool withPage)
    {
        static string? On(bool value) => value ? "true" : null;
        static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);
        return new Dictionary<string, string?>
        {
            ["q"] = Q, ["sourceId"] = Number(SourceId), ["folderId"] = Number(FolderId), ["sub"] = FolderId is > 0 ? On(Sub) : null,
            ["ownerId"] = Number(OwnerId), ["assignment"] = Assignment, ["state"] = State, ["review"] = Review, ["unused"] = Number(Unused), ["includeRemoved"] = On(IncludeRemoved), ["copies"] = On(Copies),
            ["sort"] = SortOrDefault == "name" ? null : SortOrDefault, ["p"] = withPage && P > 1 ? Number(P) : null, ["size"] = Number(SizeRoute)
        };
    }

    /// <summary>The link to sort by a column: the first click sorts ascending, the next one descending.</summary>
    public string SortLink(string column)
    {
        var route = Route(withPage: false);
        route["sort"] = SortOrDefault == column ? "-" + column : column == "name" ? null : column;
        return Url.Page("Accounts")! + "?" + GroupsModel.QueryString(route);
    }

    /// <summary>The accounts of the current filters with their last review result, in the reader's language, as CSV.</summary>
    public async Task<IActionResult> OnGetExportAsync(CancellationToken ct)
    {
        if (!Valid())
            return BadRequest();
        // Read again below with the owners of the accounts found.
        Organization = await Organization.LoadAsync(db, [], ct);
        var ui = Ui;
        var rows = await Query().Take(OperationsModel.ExportLimit).Select(r => new
        {
            Item = r,
            Last = (from decision in db.Decisions
                    join review in db.Reviews on decision.ReviewId equals review.Id
                    where review.GroupId == r.Row.Group.Id
                    orderby decision.At descending
                    select new { decision.Choice, decision.At, decision.Comment, review.ResolutionNote }).FirstOrDefault()
        }).ToArrayAsync(ct);
        Organization = await Organization.LoadAsync(db, rows.Select(r => r.Item.Row.Setting?.OwnerId), ct);
        Self = await AccountLinks.SelfAsync(db, rows.Where(r => Reviewed(r.Item)).Select(r => r.Item.Row.Group.Id).ToArray(), ct);
        await using (var tx = await db.WriteAsync(ct))
        {
            audit.Record(Actor, "account.export", "accounts");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return Csv.Download(ui, "accounts",
            ["accounts.col.account", "account.login", "account.address", "groups.filter.source", "account.status", "account.last-sign-in", "account.created", "account.expires",
                "groups.col.folder", "accounts.col.reviewer", "groups.col.reviewed", "accounts.col.result", "accounts.col.comment", "review.resolution", "group.object-id"],
            rows.Select(r =>
            {
                var account = r.Item.Row.Group;
                return new[]
                {
                    account.Name, account.Login, account.Address, r.Item.Row.Source.Name,
                    ui.T(account.Missing ? "account.removed" : account.Enabled switch { null => "account.unknown", true => "account.enabled", false => "account.disabled" }),
                    r.Item.Row.LastSignInAt is { } signedIn ? Csv.Time(ui, signedIn) : ui.T(r.Item.Row.Source.SignInsRead ? "account.no-sign-in" : "account.sign-in-unread"),
                    Csv.Time(ui, account.AccountCreatedAt), Csv.Time(ui, account.AccountExpiresAt),
                    Organization.Path(r.Item.Row.Setting?.FolderId, ui), Reviewer(r.Item, ui), Csv.Time(ui, r.Item.LastReviewAt),
                    r.Last is null ? null : ui.Choice(r.Last.Choice, account: true), r.Last?.Comment,
                    r.Last?.ResolutionNote is { } note ? ui.Msg(note) : null, account.ExternalId
                };
            }));
    }

    /// <summary>Whether the account gets reviews of its own.</summary>
    public bool Reviewed(AccountListRow item) => item.Row is { LinkedToId: null, Source.Enabled: true, Group: { Missing: false, Enabled: not false } } &&
        Organization.Ignoring(item.Row.Setting?.FolderId) is null;

    public Ownership Owner(AccountListRow item) => Organization.Owner(item.Row.Setting?.OwnerId, item.Row.Setting?.FolderId, Self.GetValueOrDefault(item.Row.Group.Id));

    private string Reviewer(AccountListRow item, Ui ui) => item.Row.LinkedToId is not null ? ui.T("accounts.linked-owner")
        : !Reviewed(item) ? ui.T("accounts.not-reviewed")
        : Owner(item) is { UserId: not null } owner ? owner.User?.Name ?? owner.Name(ui) : ui.T("folders.inherits-nobody");

    private bool Valid() => Unused is null or (>= 1 and <= 3650) &&
        ModelState.ErrorCount == 0 && Q is not { Length: > 200 } && (Assignment is null || GroupsModel.Assignments.Contains(Assignment)) && (State is null || States.Contains(State)) && (Review is null || ReviewFilters.Contains(Review));

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        P = AdminInput.Page(P);
        Organization = await Organization.LoadAsync(db, [], ct);
        var page = await Query().Skip((P - 1) * Size).Take(Size + 1).ToArrayAsync(ct);
        HasNext = page.Length > Size;
        Rows = HasNext ? page[..Size] : page;
        Organization = await Organization.LoadAsync(db, Rows.Select(r => r.Row.Setting?.OwnerId), ct);
        Self = await AccountLinks.SelfAsync(db, Rows.Select(r => r.Row.Group.Id).ToArray(), ct);
        var shown = Rows.Select(r => r.Row.Group.Id).ToArray();
        CopiesOf = (await (from link in AccountLinks.Query(db)
                           where shown.Contains(link.OriginalId)
                           join copy in db.Objects on link.CopyId equals copy.Id
                           join source in db.Sources on copy.SourceId equals source.Id
                           where !copy.Missing
                           orderby source.Name, copy.Id
                           select new { link.OriginalId, copy.Id, copy.Name, Source = source.Name }).ToArrayAsync(ct))
            .ToLookup(c => c.OriginalId, c => new LinkedGroup(c.Id, c.Name, c.Source));
        if (Rows.Length > 0)
            OwnerChoices = await Organization.PickAsync(db, null, ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new SourceInfo { Id = s.Id, Name = s.Name, Kind = s.Kind, Enabled = s.Enabled, LastSuccessAt = s.LastSuccessAt }).ToArrayAsync(ct);
        if (OwnerId is { } owner)
            FilterOwner = await Organization.People(db).SingleOrDefaultAsync(p => p.Id == owner, ct);
        return Page();
    }

    // Needs the organization for the folder filters.
    internal IQueryable<AccountListRow> Query() => Sorted(Filter((Unused is { } days
        ? UnusedSince(AdminQueries.Accounts(db), clock.GetUtcNow().AddDays(-days)) : AdminQueries.Accounts(db)).Select(row => new AccountListRow
    {
        Row = row,
        LastReviewAt = row.Setting == null ? null : row.Setting.LastReviewedAt,
        Open = db.Reviews.Any(r => r.GroupId == row.Group.Id && r.ClosedAt == null),
        Overdue = db.Reviews.Any(r => r.GroupId == row.Group.Id && r.ClosedAt == null && r.Overdue),
        Reported = db.Reviews.Any(r => r.GroupId == row.Group.Id && r.State == ReviewState.IssueReported && r.ResolutionNote == null)
    })));

    /// <summary>
    /// Accounts that nobody signed in to since then. One without any sign-in counts from its creation, so a new account is
    /// not taken for an unused one. Sources that give no sign-in dates are left out: nothing is known about their accounts.
    /// A sign-in to the Entra copy of an AD account counts as well.
    /// </summary>
    internal static IQueryable<GroupRow> UnusedSince(IQueryable<GroupRow> rows, DateTimeOffset since) => rows.Where(r => r.Source.SignInsRead &&
        (r.LastSignInAt < since || (r.LastSignInAt == null && (r.Group.AccountCreatedAt == null || r.Group.AccountCreatedAt < since))));

    private IQueryable<AccountListRow> Sorted(IQueryable<AccountListRow> rows) => (SortOrDefault switch
    {
        "-name" => rows.OrderByDescending(r => r.Row.Group.Name),
        // No sign-in and no review count as the longest ago.
        "sign-in" => rows.OrderBy(r => r.Row.LastSignInAt != null).ThenBy(r => r.Row.LastSignInAt).ThenBy(r => r.Row.Group.Name),
        "-sign-in" => rows.OrderBy(r => r.Row.LastSignInAt == null).ThenByDescending(r => r.Row.LastSignInAt).ThenBy(r => r.Row.Group.Name),
        "reviewed" => rows.OrderBy(r => r.LastReviewAt != null).ThenBy(r => r.LastReviewAt).ThenBy(r => r.Row.Group.Name),
        "-reviewed" => rows.OrderBy(r => r.LastReviewAt == null).ThenByDescending(r => r.LastReviewAt).ThenBy(r => r.Row.Group.Name),
        _ => rows.OrderBy(r => r.Row.Group.Name)
    }).ThenBy(r => r.Row.Group.Id);

    private IQueryable<AccountListRow> Filter(IQueryable<AccountListRow> rows)
    {
        rows = rows.Where(r => !r.Row.Group.Foreign);
        if (!IncludeRemoved)
            rows = rows.Where(r => !r.Row.Group.Missing);
        if (AdminInput.Optional(Q) is { } search)
        {
            var pattern = AdminInput.SearchPattern(search);
            rows = rows.Where(r => EF.Functions.ILike(r.Row.Group.Name, pattern) || EF.Functions.ILike(r.Row.Group.ExternalId, pattern) ||
                (r.Row.Group.Login != null && EF.Functions.ILike(r.Row.Group.Login, pattern)) ||
                (r.Row.Group.Address != null && EF.Functions.ILike(r.Row.Group.Address, pattern)) ||
                // The copy has no row of its own, so its sign-in name leads to the AD account.
                AccountLinks.Query(db).Any(l => l.OriginalId == r.Row.Group.Id && db.Objects.Any(c => c.Id == l.CopyId && !c.Missing &&
                    c.Login != null && EF.Functions.ILike(c.Login, pattern))));
        }
        if (!Copies && SourceId is null)
            rows = rows.Where(r => r.Row.LinkedToId == null);
        if (SourceId is { } source)
            rows = rows.Where(r => r.Row.Source.Id == source);
        if (FolderId == 0)
            rows = rows.Where(r => r.Row.Setting == null || r.Row.Setting.FolderId == null);
        else if (FolderId is { } folder)
        {
            var folders = Sub ? Organization.Folders.Where(f => Organization.IsDescendantOrSelf(f.Id, folder)).Select(f => f.Id).ToArray() : [folder];
            rows = rows.Where(r => r.Row.Setting != null && r.Row.Setting.FolderId != null && folders.Contains(r.Row.Setting.FolderId.Value));
        }
        var ignored = Organization.Ignored();
        if (OwnerId is not null || Assignment is not null)
            rows = rows.Where(r => r.Row.LinkedToId == null && r.Row.Source.Enabled && r.Row.Group.Enabled != false &&
                (r.Row.Setting == null || r.Row.Setting.FolderId == null || !ignored.Contains(r.Row.Setting.FolderId.Value)));
        if (OwnerId is { } owner)
        {
            var from = Organization.Folders.Where(f => Organization.Owner(null, f.Id).UserId == owner).Select(f => f.Id).ToArray();
            rows = rows.Where(r => r.Row.Setting != null && (r.Row.Setting.OwnerId == owner ||
                (r.Row.Setting.OwnerId == null && r.Row.Setting.FolderId != null && from.Contains(r.Row.Setting.FolderId.Value))));
        }
        var inherited = Organization.WithInheritedOwner();
        rows = Assignment switch
        {
            "direct" => rows.Where(r => r.Row.Setting != null && r.Row.Setting.OwnerId != null),
            "inherited" => rows.Where(r => r.Row.Setting != null && r.Row.Setting.OwnerId == null && r.Row.Setting.FolderId != null &&
                inherited.Contains(r.Row.Setting.FolderId.Value)),
            "none" => rows.Where(r => r.Row.Setting == null || (r.Row.Setting.OwnerId == null &&
                (r.Row.Setting.FolderId == null || !inherited.Contains(r.Row.Setting.FolderId.Value)))),
            _ => rows
        };
        rows = State switch
        {
            "enabled" => rows.Where(r => r.Row.Group.Enabled == true),
            "disabled" => rows.Where(r => r.Row.Group.Enabled == false),
            _ => rows
        };
        return Review switch
        {
            "open" => rows.Where(r => r.Open),
            "overdue" => rows.Where(r => r.Overdue),
            "reported" => rows.Where(r => r.Reported),
            "ignored" => rows.Where(r => r.Row.Setting != null && r.Row.Setting.FolderId != null && ignored.Contains(r.Row.Setting.FolderId.Value)),
            // A copy never has a review of its own: that of the AD account covers it.
            "never" => rows.Where(r => r.LastReviewAt == null && r.Row.LinkedToId == null &&
                (r.Row.Setting == null || r.Row.Setting.FolderId == null || !ignored.Contains(r.Row.Setting.FolderId.Value))),
            _ => rows
        };
    }
}
