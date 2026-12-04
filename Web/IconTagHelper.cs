using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Acre.Web;

/// <summary>Renders <c>&lt;icon name="users" /&gt;</c> as an inline Tabler icon, so icons need no extra request or CSP exception.</summary>
[HtmlTargetElement("icon", Attributes = "name", TagStructure = TagStructure.WithoutEndTag)]
public sealed class IconTagHelper : TagHelper
{
    private static readonly FrozenDictionary<string, string> Table = Load();

    public string Name { get; set; } = "";

    internal static bool Exists(string name) => Table.ContainsKey(name);

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (!Table.TryGetValue(Name, out var paths))
            throw new InvalidOperationException($"Unknown icon '{Name}'. Add it to tools/assets/build.mjs and rerun the build.");
        output.TagName = "svg";
        output.TagMode = TagMode.StartTagAndEndTag;
        var classes = output.Attributes.TryGetAttribute("class", out var existing) ? $"icon {existing.Value}" : "icon";
        output.Attributes.SetAttribute("class", classes);
        output.Attributes.SetAttribute("xmlns", "http://www.w3.org/2000/svg");
        output.Attributes.SetAttribute("width", "24");
        output.Attributes.SetAttribute("height", "24");
        output.Attributes.SetAttribute("viewBox", "0 0 24 24");
        output.Attributes.SetAttribute("fill", "none");
        output.Attributes.SetAttribute("stroke", "currentColor");
        output.Attributes.SetAttribute("stroke-width", "2");
        output.Attributes.SetAttribute("stroke-linecap", "round");
        output.Attributes.SetAttribute("stroke-linejoin", "round");
        output.Attributes.SetAttribute("aria-hidden", "true");
        output.Attributes.SetAttribute("focusable", "false");
        output.Content.SetHtmlContent(paths);
    }

    private static FrozenDictionary<string, string> Load()
    {
        using var stream = typeof(IconTagHelper).Assembly.GetManifestResourceStream("Acre.Web.icons.json")
            ?? throw new InvalidOperationException("The icon table is not embedded.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.ToFrozenDictionary();
    }
}
