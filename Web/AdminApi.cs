using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Acre.Pages.Admin;
using Acre.SingleSignOn;
using Microsoft.EntityFrameworkCore;

namespace Acre.Web;

/// <summary>JSON lookups for the searchable pickers. Pages still work without script; these only make them faster to use.</summary>
public static class AdminApi
{
    public static void MapAdminApi(this IEndpointRouteBuilder app, string policy)
    {
        app.MapGet("/Admin/api/people", async (string? q, AcreDb db, Ui ui, CancellationToken ct) =>
        {
            if (q?.Length > 200)
                return Results.BadRequest();
            var people = await Acre.Pages.Admin.Organization.PickAsync(db, q, ct);
            return Results.Json(people.Take(AdminInput.PageSize)
                .Select(p => new { value = p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), text = p.Label(ui) }));
        }).RequireAuthorization(policy);
        app.MapGet("/Admin/api/groups/{source:long}", async (long source, string? q, AcreDb db, HttpContext context, CancellationToken ct) =>
        {
            if (!context.User.IsAdmin())
                return Results.Forbid();
            if (q?.Length > 200)
                return Results.BadRequest();
            var pattern = AdminInput.SearchPattern(q?.Trim() ?? "");
            var groups = await db.Objects.AsNoTracking()
                .Where(o => o.SourceId == source && o.Kind == ObjectKind.Group && !o.Missing && EF.Functions.ILike(o.Name, pattern))
                .OrderBy(o => o.Name).ThenBy(o => o.Id).Take(AdminInput.PageSize).Select(o => new { o.Id, o.Name }).ToArrayAsync(ct);
            return Results.Json(groups.Select(g => new { value = g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), text = g.Name }));
        }).RequireAuthorization(policy);
        app.MapGet("/Admin/api/directory-groups/{provider:long}", async (long provider, string? q, AcreDb db, LdapSignIn ldap, HttpContext context, CancellationToken ct) =>
        {
            if (!context.User.IsAdmin())
                return Results.Forbid();
            if (q?.Length > 200)
                return Results.BadRequest();
            if (await db.SignInProviders.AsNoTracking().SingleOrDefaultAsync(p => p.Id == provider, ct) is not { } found || !LdapSignIn.Handles(found.Kind))
                return Results.NotFound();
            try
            {
                // With the DN: two groups in different places can have the same name.
                return Results.Json((await ldap.FindGroupsAsync(found, q, ct)).Select(g => new { value = g.Id, text = $"{g.Name} ({g.Dn})" }));
            }
            catch (DirectoryFailure) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
        }).RequireAuthorization(policy);
    }
}
