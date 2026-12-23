using System.Collections.Frozen;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Acre.Web;

public sealed record DocHeading(int Level, string Text, string Id);

/// <summary>A page of the documentation. <paramref name="Path"/> is its file without .md, such as guide/email.</summary>
public sealed record DocPage(string Path, string Section, string Title, string Text)
{
    public string Url => Path == Documentation.Home ? Documentation.Root : $"{Documentation.Root}/{Path}";
}

public sealed record DocSection(string Title, IReadOnlyList<DocPage> Pages);

public sealed record DocHit(DocPage Page, string Snippet);

/// <summary>
/// The documentation inside the console. The Markdown files in docs/ are built into the app, so what is shown always fits
/// the version that runs, also without internet access. The same files make the GitHub Pages site (docs/.vitepress).
/// </summary>
public sealed partial class Documentation
{
    public const string Root = "/Admin/Docs";
    public const string Home = "index";
    private const string Prefix = "Acre.Docs/";
    private const int MaxHits = 12;

    // Raw HTML is shown as text: the pages are written without it.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAlertBlocks().DisableHtml().Build();

    private readonly FrozenDictionary<string, DocPage> pages;
    private readonly FrozenDictionary<string, string> sources;

    public Documentation()
    {
        var nav = JsonSerializer.Deserialize<NavSection[]>(Read("nav", ".json")!, JsonSerializerOptions.Web)!;
        var texts = nav.SelectMany(s => s.Pages).ToDictionary(p => p, p => Read(p, ".md") ?? throw new InvalidOperationException($"docs/{p}.md is missing."));
        sources = texts.ToFrozenDictionary();
        Sections = nav.Select(s => new DocSection(s.Title, s.Pages.Select(p => new DocPage(p, s.Title, TitleLine().Match(texts[p]).Groups[1].Value.Trim(), Plain(texts[p]))).ToArray())).ToArray();
        Pages = Sections.SelectMany(s => s.Pages).ToArray();
        pages = Pages.ToFrozenDictionary(p => p.Path);
    }

    public IReadOnlyList<DocSection> Sections { get; }
    public IReadOnlyList<DocPage> Pages { get; }

    public DocPage? Find(string? path) => pages.GetValueOrDefault(string.IsNullOrEmpty(path) ? Home : path.Trim('/'));

    /// <summary>The page as HTML without its title, and its headings for the table of contents.</summary>
    public (string Html, IReadOnlyList<DocHeading> Headings) Render(DocPage page, string copy, string copied)
    {
        var document = Markdown.Parse(sources[page.Path], Pipeline);
        var headings = new List<DocHeading>();
        var used = new Dictionary<string, int>();
        foreach (var heading in document.Descendants<HeadingBlock>().ToArray())
        {
            var text = TextOf(heading.Inline);
            var id = Slug(text);
            used[id] = used.TryGetValue(id, out var n) ? n + 1 : 0;
            if (used[id] > 0)
                id += $"-{used[id]}";
            // The page shows the title itself; it still counts for repeated anchors, as on the website.
            if (heading.Level == 1)
            {
                heading.Parent!.Remove(heading);
                continue;
            }
            heading.GetAttributes().Id = id;
            if (heading.Level < 4)
                headings.Add(new DocHeading(heading.Level, text, id));
        }
        foreach (var table in document.Descendants<Table>())
            table.GetAttributes().AddClass("table");
        foreach (var link in document.Descendants<LinkInline>())
            Link(page, link);
        foreach (var link in document.Descendants<AutolinkInline>())
            External(link);

        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<CodeBlockRenderer>(new CopyableCode(copy, copied));
        renderer.Render(document);
        return (writer.ToString(), headings);
    }

    /// <summary>The pages that contain every word, those with a match in the title first, then those with the words side by side.</summary>
    public IReadOnlyList<DocHit> Search(string? query)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToArray();
        if (words.Length == 0)
            return [];
        static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
        var phrase = string.Join(' ', words);
        return Pages.Where(p => words.All(w => Has(p.Title, w) || Has(p.Text, w)))
            .OrderByDescending(p => words.Count(w => Has(p.Title, w))).ThenByDescending(p => Has(p.Text, phrase)).Take(MaxHits)
            .Select(p =>
            {
                var at = p.Text.IndexOf(Has(p.Text, phrase) ? phrase : words[0], StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    return new DocHit(p, "");
                var start = Math.Max(0, at - 50);
                var end = Math.Min(p.Text.Length, at + 110);
                return new DocHit(p, (start > 0 ? "…" : "") + p.Text[start..end].Trim() + (end < p.Text.Length ? "…" : ""));
            }).ToArray();
    }

    /// <summary>The anchor of a heading; docs/.vitepress/config.mjs makes the same ones.</summary>
    public static string Slug(string text) => NotWord().Replace(text.ToLowerInvariant(), "-").Trim('-');

    public static void MapImages(IEndpointRouteBuilder app, string policy) =>
        app.MapGet(Root + "/assets/{**file}", (string file, HttpContext context) =>
        {
            if (!file.EndsWith(".png", StringComparison.Ordinal) || typeof(Documentation).Assembly.GetManifestResourceStream($"{Prefix}assets/{file}") is not { } image)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.Stream(image, "image/png");
        }).RequireAuthorization(policy);

    private static void Link(DocPage page, LinkInline link)
    {
        var url = link.Url ?? "";
        if (link.IsImage)
        {
            link.Url = $"{Root}/{Resolve(page.Path, url)}";
            link.GetAttributes().AddProperty("loading", "lazy");
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out _) && !url.StartsWith('/'))
            External(link);
        else if (!url.StartsWith('#'))
        {
            var parts = url.Split('#', 2);
            var target = Resolve(page.Path, parts[0].EndsWith(".md", StringComparison.Ordinal) ? parts[0][..^3] : parts[0]);
            link.Url = (target == Home ? Root : $"{Root}/{target}") + (parts.Length > 1 ? "#" + parts[1] : "");
        }
    }

    private static void External(MarkdownObject link)
    {
        link.GetAttributes().AddProperty("target", "_blank");
        link.GetAttributes().AddProperty("rel", "noopener noreferrer");
    }

    /// <summary>Resolves ../operations/upgrades as seen from the page that links to it.</summary>
    internal static string Resolve(string from, string href)
    {
        var parts = new List<string>(from.Split('/')[..^1]);
        foreach (var part in href.Split('/'))
        {
            if (part == ".." && parts.Count > 0)
                parts.RemoveAt(parts.Count - 1);
            else if (part is not ("" or "." or ".."))
                parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string TextOf(ContainerInline? inline) => string.Concat((inline?.Descendants() ?? []).Select(i => i switch
    {
        LiteralInline literal => literal.Content.ToString(),
        CodeInline code => code.Content,
        LineBreakInline => " ",
        _ => ""
    }));

    /// <summary>The readable text for the search, without Markdown signs and link targets.</summary>
    private static string Plain(string markdown) =>
        Spaces().Replace(Signs().Replace(Emphasis().Replace(LinkTarget().Replace(markdown, "$1"), ""), " "), " ").Trim();

    private static string? Read(string name, string extension)
    {
        using var stream = typeof(Documentation).Assembly.GetManifestResourceStream(Prefix + name + extension);
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^#\s+(.+)$", RegexOptions.Multiline)] private static partial Regex TitleLine();
    [GeneratedRegex(@"[^\p{L}\p{N}]+")] private static partial Regex NotWord();
    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")] private static partial Regex LinkTarget();
    [GeneratedRegex(@"\[!\w+\]|[#>|]+|-{3,}")] private static partial Regex Signs();
    [GeneratedRegex("[*`]+")] private static partial Regex Emphasis();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    private sealed record NavSection(string Title, string[] Pages);

    /// <summary>Code with a button that copies it, like the commands of the setup guides.</summary>
    private sealed class CopyableCode(string copy, string copied) : HtmlObjectRenderer<CodeBlock>
    {
        private int count;

        protected override void Write(HtmlRenderer renderer, CodeBlock block)
        {
            var id = $"code-{++count}";
            var language = (block as FencedCodeBlock)?.Info ?? "";
            renderer.Write($"""<div class="guide-command"><div class="guide-command-bar"><span>{WebUtility.HtmlEncode(language)}</span><button type="button" class="btn btn-sm btn-ghost-secondary" data-copy="{id}" data-copied="{WebUtility.HtmlEncode(copied)}"><span data-copy-label>{WebUtility.HtmlEncode(copy)}</span></button></div><pre id="{id}" class="guide-code" tabindex="0"><code>""");
            renderer.WriteLeafRawLines(block, true, true);
            renderer.Write("</code></pre></div>");
        }
    }
}

/// <summary>The documentation page that explains a page of the console.</summary>
public static class DocsHelp
{
    public static readonly IReadOnlyDictionary<string, string> Topics = new Dictionary<string, string>
    {
        ["/Admin/Index"] = "getting-started/first-setup#getting-started-list",
        ["/Admin/Groups"] = "guide/organization#review-items",
        ["/Admin/Group"] = "guide/organization#review-items",
        ["/Admin/Accounts"] = "guide/organization#accounts",
        ["/Admin/DirectoryAccount"] = "guide/organization#accounts",
        ["/Admin/Folders"] = "guide/organization#folders",
        ["/Admin/FolderRules"] = "guide/organization#dynamic-rules",
        ["/Admin/Owners"] = "guide/organization#owners",
        ["/Admin/Owner"] = "guide/organization#owner-overview",
        ["/Admin/Reviews"] = "guide/reviews",
        ["/Admin/Review"] = "guide/reviews#a-review-s-page",
        ["/Admin/Integrations"] = "guide/directories",
        ["/Admin/Source"] = "guide/directories",
        ["/Admin/Operations"] = "guide/activity",
        ["/Admin/Operations:changes"] = "guide/organization#change-history",
        ["/Admin/Operations:outbox"] = "guide/email#delivery-and-retries",
        ["/Admin/Operations:audit"] = "guide/activity#the-audit-log",
        ["/Admin/Settings"] = "getting-started/first-setup",
        ["/Admin/Settings:schedule"] = "guide/schedules",
        ["/Admin/Settings:email"] = "guide/email",
        ["/Admin/Settings:mails"] = "guide/email#mail-design",
        ["/Admin/Settings:branding"] = "guide/branding",
        ["/Admin/Certificate"] = "operations/certificates",
        ["/Admin/Trust"] = "operations/certificates#enterprise-ca-for-ldaps-and-smtp",
        ["/Admin/Access"] = "operations/admin-access",
        ["/Admin/Administrators"] = "operations/administrators",
        ["/Admin/SignIn"] = "operations/single-sign-on",
        ["/Admin/Account"] = "operations/administrators#your-own-account",
        ["/Admin/Exports"] = "operations/backup-restore#membership-exports"
    };

    public static string? Url(string page, string? tab) =>
        (Topics.GetValueOrDefault($"{page}:{tab}") ?? Topics.GetValueOrDefault(page)) is { } topic ? $"{Documentation.Root}/{topic}" : null;
}
