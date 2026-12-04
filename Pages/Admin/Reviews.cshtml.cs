using Acre.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class ReviewsModel(AcreDb db) : AdminPage
{
    [BindProperty(SupportsGet = true)] public long? GroupId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public GroupName? Group { get; private set; }
    public Row[] Rows { get; private set; } = [];
    public bool HasNext { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || Status is not (null or "active" or "blocked" or "overdue" or "issues" or "all"))
            return BadRequest();

        P = AdminInput.Page(P);
        Status ??= GroupId is null ? "active" : "all";
        var reviews = db.Reviews.AsNoTracking();
        if (GroupId is { } groupId)
        {
            Group = await db.Objects.AsNoTracking().Where(g => g.Id == groupId && g.Kind == ObjectKind.Group)
                .Select(g => new GroupName(g.Id, g.Name)).SingleOrDefaultAsync(ct);
            if (Group is null)
                return NotFound();
            reviews = reviews.Where(r => r.GroupId == groupId);
        }
        reviews = Status switch
        {
            "active" => reviews.Where(r => r.State == ReviewState.Blocked || r.State == ReviewState.Open),
            "blocked" => reviews.Where(r => r.State == ReviewState.Blocked),
            "overdue" => reviews.Where(r => (r.State == ReviewState.Open || r.State == ReviewState.Blocked) && r.Overdue),
            "issues" => reviews.Where(r => r.State == ReviewState.IssueReported && r.ResolutionNote == null),
            _ => reviews
        };
        var rows = await (from review in reviews
                          join directoryGroup in db.Objects.AsNoTracking() on review.GroupId equals directoryGroup.Id
                          join source in db.Sources.AsNoTracking() on directoryGroup.SourceId equals source.Id
                          orderby review.OpenedAt descending, review.Id descending
                          select new Row(review.Id, directoryGroup.Name, source.Name, review.State, review.Overdue,
                              review.OpenedAt, review.Deadline))
            .Skip((P - 1) * AdminInput.PageSize).Take(AdminInput.PageSize + 1).ToArrayAsync(ct);
        HasNext = rows.Length > AdminInput.PageSize;
        Rows = HasNext ? rows[..AdminInput.PageSize] : rows;
        return Page();
    }

    public sealed record GroupName(long Id, string Name);
    public sealed record Row(long Id, string GroupName, string SourceName, ReviewState State, bool Overdue,
        DateTimeOffset OpenedAt, DateTimeOffset? Deadline);
}
