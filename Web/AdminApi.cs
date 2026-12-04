using Acre.Data;
using Acre.Localization;
using Acre.Pages.Admin;

namespace Acre.Web;

/// <summary>JSON lookups for the searchable pickers. Pages still work without script; these only make them faster to use.</summary>
public static class AdminApi
{
    public static void MapAdminApi(this IEndpointRouteBuilder app, string policy) =>
        app.MapGet("/Admin/api/people", async (string? q, AcreDb db, Ui ui, CancellationToken ct) =>
        {
            if (q?.Length > 200)
                return Results.BadRequest();
            var people = await Acre.Pages.Admin.Organization.PickAsync(db, q, ct);
            return Results.Json(people.Take(AdminInput.PageSize)
                .Select(p => new { value = p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), text = p.Label(ui) }));
        }).RequireAuthorization(policy);
}
