using System.Text;
using Acre.Web;
using Xunit;

namespace Acre.Tests;

public class BrandingTests
{
    [Fact]
    public void Raster_images_are_recognized_by_content()
    {
        Assert.Equal("image/png", Branding.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Equal("image/jpeg", Branding.Sniff([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/webp", Branding.Sniff(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 ")));
        Assert.Null(Branding.Sniff(Encoding.ASCII.GetBytes("GIF89a")));
    }

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10"/></svg>""", true)]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>""", false)]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"/>""", false)]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" xmlns:x="http://www.w3.org/1999/xlink"><image x:href="https://evil.example/a.png"/></svg>""", false)]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><foreignObject/></svg>""", false)]
    [InlineData("""<!DOCTYPE svg [<!ENTITY a "b">]><svg xmlns="http://www.w3.org/2000/svg"/>""", false)]
    [InlineData("""<html xmlns="http://www.w3.org/1999/xhtml"/>""", false)]
    public void Only_script_free_svg_is_accepted(string svg, bool accepted) =>
        Assert.Equal(accepted, Branding.Sniff(Encoding.UTF8.GetBytes(svg)) == "image/svg+xml");

    [Theory]
    [InlineData("#0f766e", true)]
    [InlineData("#ABCDEF", true)]
    [InlineData("0f766e", false)]
    [InlineData("#0f766", false)]
    [InlineData("#0f766g", false)]
    [InlineData("red", false)]
    public void Colours_must_be_hex(string value, bool valid) => Assert.Equal(valid, Brand.IsColor(value));

    [Fact]
    public void Theme_applies_colour_radius_and_font()
    {
        var brand = Brand.Default with { Color = "#dc2626", Radius = "sharp", Font = "serif" };
        var css = brand.ThemeCss();
        Assert.Contains("--tblr-primary: #dc2626;", css);
        Assert.Contains("--tblr-primary-rgb: 220, 38, 38;", css);
        Assert.Contains("--tblr-border-radius-scale: 0;", css);
        Assert.Contains("serif", css);
    }

    [Fact]
    public void Generated_icon_escapes_the_initial()
    {
        Assert.Equal("Ä", (Brand.Default with { Name = "  ärzte" }).Initial);
        Assert.Equal("A", (Brand.Default with { Name = "---" }).Initial);
        Assert.DoesNotContain("<script", (Brand.Default with { Name = "<script>" }).GeneratedIcon());
    }

    [Fact]
    public void Time_zones_are_grouped_and_labelled()
    {
        Assert.Contains(TimeZones.All, z => z.Id == "Europe/Zurich" && z.City == "Zurich" && z.Region == "Europe");
        Assert.Equal("UTC", TimeZones.All[0].Id);
        var zurich = TimeZones.All.Single(z => z.Id == "Europe/Zurich");
        Assert.Equal("Zurich (UTC+01:00)", zurich.Label(new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal("Zurich (UTC+02:00)", zurich.Label(new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.Contains(TimeZones.All, z => z.Id == "America/Argentina/Buenos_Aires" && z.City == "Argentina / Buenos Aires");
    }

    [Fact]
    public void Every_icon_the_pages_use_is_shipped()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Acre.csproj")))
            root = root.Parent!;
        var missing = System.IO.Directory.EnumerateFiles(Path.Combine(root.FullName, "Pages"), "*.cshtml", SearchOption.AllDirectories)
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "<icon name=\"([a-z0-9-]+)\"").Select(m => m.Groups[1].Value))
            .Where(name => !IconTagHelper.Exists(name)).Distinct().ToList();
        Assert.Empty(missing);
    }
}
