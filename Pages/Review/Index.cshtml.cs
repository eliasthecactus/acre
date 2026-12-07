using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Review;

/// <summary>The owner portal: every group of one packet, with a bulk approval for the ones that are fine.</summary>
[AllowAnonymous]
public sealed class IndexModel(ReviewService reviews, ReviewSession session, Ui ui) : PageModel
{
    [BindProperty] public string[] Items { get; set; } = [];
    [BindProperty(SupportsGet = true)] public int? Saved { get; set; }
    [BindProperty(SupportsGet = true)] public int? Skipped { get; set; }

    internal PortalView? View { get; private set; }
    public string? Message { get; private set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Request.Query.TryGetValue("token", out var raw))
        {
            session.Clear(Response);
            if (raw.Count == 1 && raw[0] is { } token && await reviews.ExchangeAsync(token, ct) is { } credential)
                session.Write(Response, credential);
            return LocalRedirect(ReviewSession.CleanPath);
        }
        return await ShowAsync(ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (Request.Query.ContainsKey("token"))
            return LocalRedirect(ReviewSession.CleanPath);
        if (session.Read(Request) is not { } credential)
        {
            Message = ui.T("review.msg.unavailable");
            return Page();
        }
        try
        {
            var result = await reviews.DecideAsync(credential, ReviewSession.Parse(Items), ReviewDecision.Approve, null, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            if (result is not { } outcome)
            {
                Message = ui.T("review.msg.not-current");
                return Page();
            }
            return LocalRedirect($"{ReviewSession.CleanPath}?saved={outcome.Recorded}&skipped={outcome.Skipped}");
        }
        catch (UserError error)
        {
            Error = ui.Msg(error.Message);
            return await ShowAsync(ct);
        }
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        if (session.Read(Request) is not { } credential)
        {
            Message = ui.T("review.msg.unavailable");
            return Page();
        }
        var view = await reviews.PortalAsync(credential, ct);
        switch (view.Status)
        {
            case PortalStatus.Invalid:
                session.Clear(Response);
                Message = ui.T("review.msg.not-current");
                break;
            case PortalStatus.Fallback:
                Message = ui.T("review.msg.fallback");
                break;
            default:
                View = view;
                break;
        }
        return Page();
    }
}
