using Acre.Administration;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Maintainer)]
public sealed class ReviewsModel(AcreDb db, ReviewService reviewService) : AdminPage
{
    [BindProperty(SupportsGet = true)] public long? GroupId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public long? PacketId { get; set; }
    /// <summary>Only reviews of groups, or only those of accounts.</summary>
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public static readonly string[] Filters = ["active", "fallback", "blocked", "overdue", "issues", "all"];
    public static readonly string[] Kinds = ["groups", "accounts"];

    public GroupName? Group { get; private set; }
    public Row[] Rows { get; private set; } = [];
    public bool HasNext { get; private set; }

    public ReviewPacket? Packet { get; private set; }

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    /// <summary>Approves, reports an issue for or cancels the selected reviews. Decisions apply to the snapshot version shown.</summary>
    public async Task<IActionResult> OnPostBulkAsync(string[] items, string? choice, string? comment, CancellationToken ct)
    {
        try
        {
            var selected = Acre.Pages.Review.ReviewSession.Parse(items);
            if (choice == "cancel")
            {
                if (selected.Length > ReviewService.MaxDecisions)
                    throw new UserError("err.bulk-many", ReviewService.MaxDecisions);
                var (cancelled, skipped) = await reviewService.CancelAsAdminAsync(selected.Select(i => i.ReviewId).ToArray(), Actor, ct);
                Cancelled(cancelled, skipped);
            }
            else
            {
                var decision = choice switch
                {
                    "approve" => ReviewDecision.Approve,
                    "issue" => ReviewDecision.Issue,
                    _ => throw new UserError("review.err.choice")
                };
                var (recorded, skipped) = await reviewService.DecideAsAdminAsync(selected, decision, comment, Actor, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
                var key = decision == ReviewDecision.Approve ? "notice.bulk-approved" : "notice.bulk-issue";
                if (skipped > 0)
                    Warn(key + "-skipped", recorded, skipped);
                else
                    Tell(key, recorded);
            }
        }
        catch (UserError error)
        {
            // The list is shown again after a redirect, so the selection's filters and paging stay as they were.
            Warn(error.Text);
        }
        return Back();
    }

    /// <summary>Cancels every active review of the current view, on all pages.</summary>
    public async Task<IActionResult> OnPostCancelAllAsync(CancellationToken ct)
    {
        if (Filtered() is not { } reviews || !Cancellable.Contains(Status))
            return BadRequest();
        var ids = await reviews.Where(r => r.State == ReviewState.Blocked || r.State == ReviewState.Open)
            .Select(r => r.Id).ToArrayAsync(ct);
        try
        {
            var (cancelled, skipped) = await reviewService.CancelAsAdminAsync(ids, Actor, ct);
            Cancelled(cancelled, skipped);
        }
        catch (UserError error)
        {
            // The list is shown again after a redirect, so the selection's filters and paging stay as they were.
            Warn(error.Text);
        }
        return Back();
    }

    private void Cancelled(int cancelled, int skipped)
    {
        if (skipped > 0)
            Warn("notice.reviews-cancelled-skipped", cancelled, skipped);
        else
            Tell("notice.reviews-cancelled", cancelled);
    }

    private RedirectToPageResult Back() => RedirectToPage(new { status = Status, groupId = GroupId, packetId = PacketId, kind = Kind, size = SizeRoute });

    /// <summary>The filters that show only active reviews, so their rows can be selected and cancelled.</summary>
    public static readonly string[] Cancellable = ["active", "fallback", "blocked", "overdue"];

    /// <summary>Active reviews in the current view, on all pages.</summary>
    public int ActiveTotal { get; private set; }

    private IQueryable<Acre.Data.Review>? Filtered()
    {
        if ((Status is not null && !Filters.Contains(Status)) || (Kind is not null && !Kinds.Contains(Kind)))
            return null;
        Status ??= GroupId is null ? "active" : "all";
        var reviews = db.Reviews.AsNoTracking();
        if (GroupId is { } groupId)
            reviews = reviews.Where(r => r.GroupId == groupId);
        if (PacketId is { } packetId)
            reviews = reviews.Where(r => r.PacketId == packetId);
        if (Kind is not null)
        {
            var kind = Kind == "accounts" ? ObjectKind.User : ObjectKind.Group;
            reviews = reviews.Where(r => db.Objects.Any(o => o.Id == r.GroupId && o.Kind == kind));
        }
        return Status switch
        {
            "active" => reviews.Where(r => r.State == ReviewState.Blocked || r.State == ReviewState.Open),
            "fallback" => reviews.Where(r => (r.State == ReviewState.Blocked || r.State == ReviewState.Open) && r.RoutedOwnerId == null && r.RoutedEmail != null),
            "blocked" => reviews.Where(r => r.State == ReviewState.Blocked),
            "overdue" => reviews.Where(r => (r.State == ReviewState.Open || r.State == ReviewState.Blocked) && r.Overdue),
            "issues" => reviews.Where(r => r.State == ReviewState.IssueReported && r.ResolutionNote == null),
            _ => reviews
        };
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || Filtered() is not { } reviews)
            return BadRequest();

        P = AdminInput.Page(P);
        if (GroupId is { } groupId)
        {
            Group = await db.Objects.AsNoTracking().Where(g => g.Id == groupId && (g.Kind == ObjectKind.Group || g.Kind == ObjectKind.User))
                .Select(g => new GroupName(g.Id, g.Name, g.Kind == ObjectKind.User)).SingleOrDefaultAsync(ct);
            if (Group is null)
                return NotFound();
        }
        if (PacketId is { } packetId)
        {
            Packet = await db.Packets.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packetId, ct);
            if (Packet is null)
                return NotFound();
        }
        if (Cancellable.Contains(Status))
            ActiveTotal = await reviews.CountAsync(ct);
        var rows = await (from review in reviews
                          join directoryGroup in db.Objects.AsNoTracking() on review.GroupId equals directoryGroup.Id
                          join source in db.Sources.AsNoTracking() on directoryGroup.SourceId equals source.Id
                          orderby review.OpenedAt descending, review.Id descending
                          select new Row(review.Id, directoryGroup.Name, source.Name, review.State, review.Overdue,
                              review.OpenedAt, review.Deadline, review.Version, review.RouteReason, directoryGroup.Kind == ObjectKind.User))
            .Skip((P - 1) * Size).Take(Size + 1).ToArrayAsync(ct);
        HasNext = rows.Length > Size;
        Rows = HasNext ? rows[..Size] : rows;
        return Page();
    }

    public sealed record GroupName(long Id, string Name, bool Account);
    public sealed record Row(long Id, string GroupName, string SourceName, ReviewState State, bool Overdue,
        DateTimeOffset OpenedAt, DateTimeOffset? Deadline, int Version, string? RouteReason, bool Account);
}
