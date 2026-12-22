using System.Text.RegularExpressions;
using Acre.Pages.Admin;
using Acre.Web;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Xunit;

namespace Acre.Tests;

/// <summary>The documentation must read the same in the console and on GitHub Pages.</summary>
public sealed partial class DocumentationTests
{
    private const string Prefix = "Acre.Docs/";
    private static readonly Documentation Docs = new();
    private static readonly string[] Files = typeof(Documentation).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Select(n => n[Prefix.Length..]).ToArray();

    public static TheoryData<string> Paths => new(Docs.Pages.Select(p => p.Path));

    private static string Source(string path)
    {
        using var reader = new StreamReader(typeof(Documentation).Assembly.GetManifestResourceStream($"{Prefix}{path}.md")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static (string Html, IReadOnlyList<DocHeading> Headings) Render(string path) => Docs.Render(Docs.Find(path)!, "Copy", "Copied");

    [Fact]
    public void Every_page_is_in_the_navigation_once()
    {
        var pages = Docs.Pages.Select(p => p.Path).ToArray();
        Assert.Equal(pages.Distinct().Order(StringComparer.Ordinal), pages.Order(StringComparer.Ordinal));
        Assert.Equal(Files.Where(f => f.EndsWith(".md", StringComparison.Ordinal)).Select(f => f[..^3]).Order(StringComparer.Ordinal), pages.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Files, f => f.Contains("node_modules", StringComparison.Ordinal) || f.Contains(".vitepress", StringComparison.Ordinal));
        Assert.All(Docs.Pages, p => Assert.NotEmpty(p.Title));
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void A_page_uses_only_what_both_show(string path)
    {
        var text = Code().Replace(Source(path), "");
        Assert.Single(Title().Matches(text));
        Assert.StartsWith("# ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"</?[a-zA-Z][^>:@]*>", text);
        Assert.DoesNotMatch(@"(?m)^\s*(!!!|\?\?\?|===|:::) ?", text);
        Assert.DoesNotMatch(@":(material|octicons|fontawesome)-|\{ ?[.#][\w-]+", text);
        Assert.DoesNotContain("```mermaid", Source(path), StringComparison.Ordinal);
        Assert.All(Callout().Matches(text), m => Assert.Contains(m.Groups[1].Value, new[] { "NOTE", "TIP", "IMPORTANT", "WARNING", "CAUTION" }));
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Links_and_images_lead_somewhere(string path)
    {
        // Written with .md and without a leading slash, a link works on GitHub too.
        Assert.All(MarkdownLink().Matches(Code().Replace(Source(path), "")), m =>
            Assert.Matches(@"^(https?://|mailto:|#|[\w./-]+\.(md|png)(#|$))", m.Groups[1].Value));
        var (html, _) = Render(path);
        foreach (Match link in Href().Matches(html))
        {
            var href = link.Groups[1].Value;
            if (!href.StartsWith('#') && !href.StartsWith(Documentation.Root, StringComparison.Ordinal))
            {
                Assert.Matches("^(https?://|mailto:)", href);
                continue;
            }
            var parts = href.Split('#', 2);
            AssertTopic(parts[0].Length == 0 ? path : parts[0][Documentation.Root.Length..].Trim('/'), parts.Length > 1 ? parts[1] : null, href);
        }
        foreach (Match image in Src().Matches(html))
            Assert.Contains(image.Groups[1].Value[(Documentation.Root.Length + 1)..], Files);
    }

    [Fact]
    public void Help_links_lead_to_a_section()
    {
        var pages = typeof(AdminPage).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(PageModel))).Select(t => t.Name[..^"Model".Length]).ToHashSet();
        foreach (var (page, topic) in DocsHelp.Topics)
        {
            var name = page["/Admin/".Length..].Split(':');
            Assert.Contains(name[0], pages);
            if (name is ["Settings", var tab])
                Assert.Contains(SettingsModel.Tabs, t => t.Key == tab);
            var parts = topic.Split('#', 2);
            AssertTopic(parts[0], parts.Length > 1 ? parts[1] : null, page);
        }
        // Every settings tab has help of its own, except the general one.
        Assert.All(SettingsModel.Tabs.Where(t => t.Key != "general" && !SettingsModel.TabPages.ContainsKey(t.Key)), t => Assert.Contains($"/Admin/Settings:{t.Key}", DocsHelp.Topics.Keys));
        Assert.All(SettingsModel.TabPages.Values, p => Assert.Contains($"/Admin/{p}", DocsHelp.Topics.Keys));
        Assert.Null(DocsHelp.Url("/Admin/Docs", null));
        Assert.Equal("/Admin/Docs/guide/email", DocsHelp.Url("/Admin/Settings", "email"));
    }

    private static void AssertTopic(string path, string? anchor, string link)
    {
        Assert.True(Docs.Find(path) is not null, $"{link}: no page {path}");
        if (anchor is not null)
            Assert.True(Render(Docs.Find(path)!.Path).Html.Contains($"id=\"{anchor}\"", StringComparison.Ordinal), $"{link}: no section {anchor}");
    }

    [Fact]
    public void A_page_is_rendered_for_the_console()
    {
        var (html, headings) = Render("guide/email");
        Assert.DoesNotContain("<h1", html, StringComparison.Ordinal);
        Assert.Contains("markdown-alert-warning", html, StringComparison.Ordinal);
        Assert.Contains("""src="/Admin/Docs/assets/screens/email.png""", html, StringComparison.Ordinal);
        Assert.Contains("""href="/Admin/Docs/guide/reviews#review-mails""", html, StringComparison.Ordinal);
        Assert.Contains(headings, h => h is { Level: 2, Id: "test-emails", Text: "Test emails" });
        Assert.Contains("data-copy=\"code-1\"", Render("getting-started/quickstart").Html, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer\"", Render("index").Html, StringComparison.Ordinal);
        Assert.Equal("a-review-s-page", Documentation.Slug("A review's page"));
    }

    [Fact]
    public void Search_finds_pages_with_every_word()
    {
        Assert.Equal("operations/backup-restore", Docs.Search("backup restore")[0].Page.Path);
        Assert.Contains(Docs.Search("X-FORWARDED-FOR"), h => h.Page.Path == "operations/admin-access" && h.Snippet.Contains("X-Forwarded-For", StringComparison.Ordinal));
        Assert.Empty(Docs.Search("zzz-not-there"));
        Assert.Empty(Docs.Search(" a "));
        Assert.Empty(Docs.Search(null));
    }

    [Theory]
    [InlineData("guide/email", "../operations/certificates", "operations/certificates")]
    [InlineData("guide/email", "reviews", "guide/reviews")]
    [InlineData("index", "../../../etc/passwd", "etc/passwd")]
    public void Relative_links_stay_inside(string from, string href, string expected) => Assert.Equal(expected, Documentation.Resolve(from, href));

    [GeneratedRegex(@"(?ms)^[ >]*```.*?^[ >]*```\s*$|`[^`]+`")] private static partial Regex Code();
    [GeneratedRegex(@"(?m)^# ")] private static partial Regex Title();
    [GeneratedRegex(@"\[!(\w+)\]")] private static partial Regex Callout();
    [GeneratedRegex(@"\]\(([^)\s]+)\)")] private static partial Regex MarkdownLink();
    [GeneratedRegex("href=\"([^\"]+)\"")] private static partial Regex Href();
    [GeneratedRegex("src=\"([^\"]+)\"")] private static partial Regex Src();
}
