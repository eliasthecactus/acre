using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Review;

/// <summary>One group or account of the owner's packet with its details, and the decision about it.</summary>
[AllowAnonymous]
public sealed class GroupModel(ReviewService reviews, ReviewSession session, Ui ui) : PageModel
{
    [BindProperty] public ReviewDecision? Choice { get; set; }
    [BindProperty] public string? Comment { get; set; }
    [BindProperty] public int Version { get; set; }

    /// <summary>The pages of the overview the owner came from, to return there.</summary>
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public int A { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public int Size { get; set; } = Pager.DefaultSize;

    internal PortalGroup? Group { get; private set; }
    public string? Message { get; private set; }

    public Task<IActionResult> OnGetAsync(long id, CancellationToken ct) => ShowAsync(id, ct);

    public async Task<IActionResult> OnPostAsync(long id, CancellationToken ct)
    {
        if (session.Read(Request) is not { } credential)
            return LocalRedirect(ReviewSession.CleanPath);
        if (Choice is not (ReviewDecision.Approve or ReviewDecision.Issue))
            ModelState.AddModelError(nameof(Choice), ui.T("review.err.choice"));
        if (Comment is { Length: > 8000 })
            ModelState.AddModelError(nameof(Comment), ui.T("review.err.comment-length", 8000));
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            var result = await reviews.DecideAsync(credential, [(id, Version)], Choice!.Value, Comment, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            if (result is not { } outcome)
                return LocalRedirect(ReviewSession.CleanPath);
            return LocalRedirect(ReviewSession.Overview(P, Size, outcome.Recorded, outcome.Skipped, A));
        }
        catch (UserError error)
        {
            ModelState.AddModelError(string.Empty, ui.Msg(error.Message));
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long id, CancellationToken ct)
    {
        if (session.Read(Request) is not { } credential)
            return LocalRedirect(ReviewSession.CleanPath);
        Group = await reviews.PortalGroupAsync(credential, id, ct);
        if (Group is null)
            return LocalRedirect(ReviewSession.CleanPath);
        if (!ModelState.IsValid && Version != Group.Item.Version)
            Message = ui.T("review.msg.stale-form");
        Version = Group.Item.Version;
        return Page();
    }
}
