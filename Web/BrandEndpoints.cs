using Acre.Data;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Web;

/// <summary>Serves the branding stylesheet and images. Versioned URLs are cached for a year; the version changes with every edit.</summary>
public static class BrandEndpoints
{
    // Uploaded SVG files may be opened directly; they must never run script or load anything.
    private const string ImagePolicy = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; sandbox";

    public static void MapBranding(this IEndpointRouteBuilder app)
    {
        app.MapGet("/brand/theme.css", (HttpContext context, SiteDefaults defaults) =>
        {
            Cache(context, defaults.Brand);
            return Results.Text(defaults.Brand.ThemeCss(), "text/css; charset=utf-8");
        });
        app.MapGet("/brand/{kind}", async (string kind, HttpContext context, SiteDefaults defaults, AcreDb db, CancellationToken ct) =>
        {
            if (!Brand.AssetKinds.Contains(kind))
                return Results.NotFound();
            var brand = defaults.Brand;
            context.Response.Headers.ContentSecurityPolicy = ImagePolicy;
            var asset = await db.BrandAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Kind == kind, ct);
            if (asset is null && kind == Brand.DarkLogo)
                asset = await db.BrandAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Kind == Brand.Logo, ct);
            Cache(context, brand);
            if (asset is not null)
                return Results.File(asset.Data, asset.ContentType);
            return kind == Brand.Icon ? Results.Text(brand.GeneratedIcon(), "image/svg+xml; charset=utf-8") : Results.NotFound();
        });
        app.MapGet("/favicon.ico", (SiteDefaults defaults) => Results.Redirect(defaults.Brand.AssetUrl(Brand.Icon)));
    }

    private static void Cache(HttpContext context, Brand brand) =>
        context.Response.Headers.CacheControl = context.Request.Query["v"] == brand.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ? "public, max-age=31536000, immutable"
            : "no-cache";
}
