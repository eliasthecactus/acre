using System.Globalization;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Review;

/// <summary>The owner portal: every group and account of one packet, with a bulk approval for the ones that are fine.</summary>
[AllowAnonymous]
public sealed class IndexModel(ReviewService reviews, ReviewSession session, Ui ui) : PageModel
{
    [BindProperty] public string[] Items { get; set; } = [];
    /// <summary>The selected accounts. They have a form of their own, with a choice.</summary>
    [BindProperty] public string[] Accounts { get; set; } = [];
    [BindProperty] public ReviewDecision? Choice { get; set; }
    [BindProperty(SupportsGet = true)] public int? Saved { get; set; }
    [BindProperty(SupportsGet = true)] public int? Skipped { get; set; }

    /// <summary>The page of open review items, of open accounts, and of decided ones.</summary>
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public int A { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public int Done { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public int Size { get; set; } = Pager.DefaultSize;

    internal PortalView? View { get; private set; }
    public string? Message { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Another page of open items or accounts starts the decided ones over, but not the other way round.</summary>
    internal Pager OpenPager(PortalView view) => new(view.OpenPage, view.MoreOpen, ReviewSession.CleanPath, Keep(("a", view.AccountPage)), view.Size);
    internal Pager AccountPager(PortalView view) => new(view.AccountPage, view.MoreAccounts, ReviewSession.CleanPath, Keep(("p", view.OpenPage)), view.Size, "a");
    internal Pager DonePager(PortalView view) => new(view.DonePage, view.MoreDone, ReviewSession.CleanPath,
        Keep(("p", view.OpenPage), ("a", view.AccountPage)), view.Size, "done");

    private static Dictionary<string, string?> Keep(params (string Key, int Page)[] pages) =>
        pages.Where(p => p.Page > 1).ToDictionary(p => p.Key, p => (string?)p.Page.ToString(CultureInfo.InvariantCulture));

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
        // Only the form for groups has no choice: it approves. A missing or unreadable one for accounts must not count as approval.
        if (Choice is null && (Accounts.Length > 0 || ModelState.ContainsKey(nameof(Choice))))
        {
            Error = ui.T("review.err.choice");
            return await ShowAsync(ct);
        }
        try
        {
            var result = await reviews.DecideAsync(credential, ReviewSession.Parse([.. Items, .. Accounts]), Choice ?? ReviewDecision.Approve, null, NetworkList.Text(HttpContext.Connection.RemoteIpAddress), ct);
            if (result is not { } outcome)
            {
                Message = ui.T("review.msg.not-current");
                return Page();
            }
            return LocalRedirect(ReviewSession.Overview(P, Size, outcome.Recorded, outcome.Skipped, A));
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
        var view = await reviews.PortalAsync(credential, P, A, Done, Pager.Normalize(Size), ct);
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
