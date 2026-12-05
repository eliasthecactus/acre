using Acre.Data;
using Acre.Infrastructure;
using Acre.Reviews;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class ReviewsModel(AcreDb db, ReviewService reviewService) : AdminPage
{
    [BindProperty(SupportsGet = true)] public long? GroupId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public long? PacketId { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public static readonly string[] Filters = ["active", "fallback", "blocked", "overdue", "issues", "all"];

    public GroupName? Group { get; private set; }
    public Row[] Rows { get; private set; } = [];
    public bool HasNext { get; private set; }

    public ReviewPacket? Packet { get; private set; }

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    /// <summary>Approves the selected fallback reviews, each at the snapshot version shown.</summary>
    public async Task<IActionResult> OnPostApproveAsync(string[] items, CancellationToken ct)
    {
        try
        {
            var (recorded, skipped) = await reviewService.DecideAsAdminAsync(Acre.Pages.Review.ReviewSession.Parse(items), ReviewDecision.Approve, null, Actor, ct);
            if (skipped > 0)
                Warn("notice.bulk-approved-skipped", recorded, skipped);
            else
                Tell("notice.bulk-approved", recorded);
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
        return RedirectToPage(new { status = Status, groupId = GroupId, packetId = PacketId, size = SizeRoute });
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || (Status is not null && !Filters.Contains(Status)))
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
        if (PacketId is { } packetId)
        {
            Packet = await db.Packets.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packetId, ct);
            if (Packet is null)
                return NotFound();
            reviews = reviews.Where(r => r.PacketId == packetId);
        }
        reviews = Status switch
        {
            "active" => reviews.Where(r => r.State == ReviewState.Blocked || r.State == ReviewState.Open),
            "fallback" => reviews.Where(r => (r.State == ReviewState.Blocked || r.State == ReviewState.Open) && r.RoutedOwnerId == null && r.RoutedEmail != null),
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
                              review.OpenedAt, review.Deadline, review.Version, review.RouteReason))
            .Skip((P - 1) * Size).Take(Size + 1).ToArrayAsync(ct);
        HasNext = rows.Length > Size;
        Rows = HasNext ? rows[..Size] : rows;
        return Page();
    }

    public sealed record GroupName(long Id, string Name);
    public sealed record Row(long Id, string GroupName, string SourceName, ReviewState State, bool Overdue,
        DateTimeOffset OpenedAt, DateTimeOffset? Deadline, int Version, string? RouteReason);
}
