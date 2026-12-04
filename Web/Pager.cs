using Microsoft.AspNetCore.WebUtilities;

namespace Acre.Web;

/// <summary>Previous and next links that keep the current filters.</summary>
public sealed record Pager(int Page, bool HasNext, string Path, IReadOnlyDictionary<string, string?> Query)
{
    public string Link(int page)
    {
        var query = Query.Where(x => !string.IsNullOrEmpty(x.Value) && x.Value != "False")
            .Append(new KeyValuePair<string, string?>("p", page.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return QueryHelpers.AddQueryString(Path, query);
    }
}
