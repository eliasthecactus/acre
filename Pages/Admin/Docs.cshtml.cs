using Acre.Administration;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;

namespace Acre.Pages.Admin;

/// <summary>The documentation of the installed version.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class DocsModel(Documentation docs) : AdminPage
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    public IReadOnlyList<DocSection> Sections => docs.Sections;
    public DocPage? Current { get; private set; }
    public string Html { get; private set; } = "";
    public IReadOnlyList<DocHeading> Headings { get; private set; } = [];
    public DocPage? Previous { get; private set; }
    public DocPage? Next { get; private set; }
    /// <summary>The search result, or null when nothing was searched.</summary>
    public IReadOnlyList<DocHit>? Hits { get; private set; }

    public IActionResult OnGet(string? path)
    {
        if (!string.IsNullOrWhiteSpace(Q))
        {
            Q = Q.Length > 200 ? Q[..200] : Q.Trim();
            Hits = docs.Search(Q);
            return Page();
        }
        Current = docs.Find(path);
        if (Current is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return Page();
        }
        (Html, Headings) = docs.Render(Current, Ui.T("common.copy"), Ui.T("common.copied"));
        var index = docs.Pages.ToList().IndexOf(Current);
        Previous = index > 0 ? docs.Pages[index - 1] : null;
        Next = index < docs.Pages.Count - 1 ? docs.Pages[index + 1] : null;
        return Page();
    }
}
