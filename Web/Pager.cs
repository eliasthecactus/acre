using Microsoft.AspNetCore.WebUtilities;

namespace Acre.Web;

/// <summary>Previous and next links, and the choice of rows per page, that keep the current filters.</summary>
/// <param name="Key">The query parameter of the page number, for a page with a second list.</param>
public sealed record Pager(int Page, bool HasNext, string Path, IReadOnlyDictionary<string, string?> Query, int Size = Pager.DefaultSize, string Key = "p")
{
    public const int DefaultSize = 50;
    public static readonly int[] Sizes = [25, 50, 100, 250, 500];

    /// <summary>A supported page size; anything else falls back to the default.</summary>
    public static int Normalize(int size) => Array.IndexOf(Sizes, size) >= 0 ? size : DefaultSize;

    /// <summary>The footer is needed when there is more than one page, or to return to the default size.</summary>
    public bool Visible => Page > 1 || HasNext || Size != DefaultSize;

    public string Link(int page) => Build(page, Size);

    /// <summary>The first page with another number of rows; the rows shift, so the page resets.</summary>
    public string SizeLink(int size) => Build(1, size);

    private string Build(int page, int size)
    {
        var query = Query.Where(x => !string.IsNullOrEmpty(x.Value) && x.Value != "False" && x.Key != Key && x.Key != "size")
            .Append(new KeyValuePair<string, string?>(Key, page.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (size != DefaultSize)
            query = query.Append(new KeyValuePair<string, string?>("size", size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return QueryHelpers.AddQueryString(Path, query);
    }
}
