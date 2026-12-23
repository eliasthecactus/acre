using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Maintainer)]
public sealed class ReviewModel(AcreDb db, ReviewService reviews) : AdminPage
{
    [BindProperty(SupportsGet = true)] public int? Version { get; set; }
    [BindProperty, StringLength(8000, ErrorMessage = "val.length"), Display(Name = "field.resolution-note")] public string? ResolutionNote { get; set; }
    [BindProperty] public bool RequestNew { get; set; }
    [BindProperty] public ReviewDecision? Choice { get; set; }
    [BindProperty, StringLength(8000, ErrorMessage = "val.length"), Display(Name = "review.comment")] public string? Comment { get; set; }
    [BindProperty] public int DecisionVersion { get; set; }

    public Data.Review Review { get; private set; } = null!;
    public string GroupName { get; private set; } = "";
    public string SourceName { get; private set; } = "";
    /// <summary>Whether an account is reviewed, not a group.</summary>
    public bool IsAccount { get; private set; }
    public Decision? Decision { get; private set; }
    /// <summary>Who decided, readable: the owner's name and address or the administrator's sign-in.</summary>
    public string? DecidedBy { get; private set; }
    public SnapshotData? Membership { get; private set; }
    public SnapshotVersion[] Versions { get; private set; } = [];
    public Delivery[] Mail { get; private set; } = [];
    public ReviewPacket? Packet { get; private set; }
    public string? Description { get; private set; }
    public PortalChange[] Changes { get; private set; } = [];
    public bool Actionable => Review.State is ReviewState.Open or ReviewState.Blocked;
    /// <summary>Reviews routed to the fallback mailbox are decided here by an administrator.</summary>
    public bool AdminDecides => Review.State == ReviewState.Open;

    /// <summary>Whether an owner would normally decide; an administrator's decision then replaces theirs.</summary>
    public bool OwnerRouted => Review.RoutedOwnerId is not null;

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public Task<IActionResult> OnPostReissueAsync(long id, CancellationToken ct) =>
        ApplyAsync(id, () => reviews.ReissueAsync(id, false, Actor, ct), "notice.reissue", ct);

    public Task<IActionResult> OnPostFallbackAsync(long id, CancellationToken ct) =>
        ApplyAsync(id, () => reviews.ReissueAsync(id, true, Actor, ct), "notice.fallback", ct);

    public Task<IActionResult> OnPostCancelAsync(long id, CancellationToken ct) =>
        ApplyAsync(id, async () =>
        {
            if ((await reviews.CancelAsAdminAsync([id], Actor, ct)).Cancelled == 0)
                throw new UserError("err.decision-stale");
        }, "notice.review-cancelled", ct);

    public async Task<IActionResult> OnPostDecideAsync(long id, CancellationToken ct)
    {
        if (Choice is not (ReviewDecision.Approve or ReviewDecision.Issue))
            Error("review.err.choice");
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            var (recorded, _) = await reviews.DecideAsAdminAsync([(id, DecisionVersion)], Choice!.Value, Comment, Actor, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            if (recorded == 0)
                throw new UserError("err.decision-stale");
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
        Tell("notice.decided");
        return RedirectToPage(new { id });
    }

    public Task<IActionResult> OnPostResolveAsync(long id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ResolutionNote))
            Error("err.resolution-note");
        return ApplyAsync(id, () => reviews.ResolveAsync(id, ResolutionNote, RequestNew, Actor, ct), "notice.resolved", ct);
    }

    private async Task<IActionResult> ApplyAsync(long id, Func<Task> action, string notice, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            await action();
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
        Tell(notice);
        return RedirectToPage(new { id });
    }

    private async Task<IActionResult> ShowAsync(long id, CancellationToken ct)
    {
        var detail = await (from review in db.Reviews.AsNoTracking()
                            join directoryGroup in db.Objects.AsNoTracking() on review.GroupId equals directoryGroup.Id
                            join source in db.Sources.AsNoTracking() on directoryGroup.SourceId equals source.Id
                            where review.Id == id
                            select new { Review = review, Group = directoryGroup.Name, directoryGroup.Kind, Source = source.Name }).SingleOrDefaultAsync(ct);
        if (detail is null)
            return NotFound();
        Review = detail.Review;
        GroupName = detail.Group;
        SourceName = detail.Source;
        IsAccount = detail.Kind == ObjectKind.User;
        Decision = await db.Decisions.AsNoTracking().SingleOrDefaultAsync(d => d.ReviewId == id, ct);
        if (Decision is { } decided)
            DecidedBy = await DeciderAsync(decided.Actor, ct);
        Description = await db.GroupSettings.AsNoTracking().Where(g => g.GroupId == Review.GroupId).Select(g => g.Description).SingleOrDefaultAsync(ct);
        if (Review.ChangesFrom is { } changesFrom)
            Changes = await reviews.ReviewChangesAsync(id, changesFrom, PortalChange.Limit, ct);
        Versions = await db.Snapshots.AsNoTracking().Where(s => s.ReviewId == id).OrderByDescending(s => s.Version)
            .Select(s => new SnapshotVersion(s.Version, s.CapturedAt)).ToArrayAsync(ct);
        var version = Version ?? Decision?.Version ?? Review.Version;
        if (Versions.Any(s => s.Number == version))
        {
            Version = version;
            var json = await db.Snapshots.AsNoTracking().Where(s => s.ReviewId == id && s.Version == version)
                .Select(s => s.DataJson).SingleOrDefaultAsync(ct);
            if (json is not null)
                Membership = SnapshotData.Read(json);
        }
        else if (Version is not null)
            return NotFound();
        Packet = Review.PacketId is { } packetId ? await db.Packets.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packetId, ct) : null;
        var packet = Review.PacketId;
        Mail = await db.Outbox.AsNoTracking().Where(j => j.ReviewId == id || (packet != null && j.PacketId == packet)).OrderByDescending(j => j.Id)
            .Take(AdminInput.PageSize).Select(j => new Delivery(j.Kind, j.State, j.Attempts, j.LastError, j.AcceptedAt))
            .ToArrayAsync(ct);
        DecisionVersion = Review.Version;
        return Page();
    }

    public sealed record SnapshotVersion(int Number, DateTimeOffset CapturedAt);
    public sealed record Delivery(JobKind Kind, JobState State, int Attempts, string? LastError, DateTimeOffset? AcceptedAt);

    private async Task<string> DeciderAsync(string actor, CancellationToken ct)
    {
        const string owner = "directory-user:";
        if (actor.StartsWith(owner, StringComparison.Ordinal) && long.TryParse(actor[owner.Length..], out var ownerId))
        {
            var person = await db.Objects.AsNoTracking().Where(o => o.Id == ownerId).Select(o => new { o.Name, o.Address }).SingleOrDefaultAsync(ct);
            if (person is not null)
                return person.Address is { Length: > 0 } address && address != person.Name ? $"{person.Name} <{address}>" : person.Name;
        }
        return await db.Users.AsNoTracking().Where(u => u.Id == actor).Select(u => u.Email ?? db.SsoAccounts.Where(a => a.UserId == u.Id).Select(a => a.Label).FirstOrDefault()).SingleOrDefaultAsync(ct) ?? actor;
    }
}
