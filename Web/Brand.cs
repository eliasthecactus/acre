using System.Globalization;
using System.Net;
using System.Text;

namespace Acre.Web;

/// <summary>How the organization presents Acre: its name, colours, typography and which images it uploaded.</summary>
public sealed record Brand(string Name, string Color, string Base, string Font, string Radius, string? SupportEmail, int Version,
    IReadOnlySet<string> Assets)
{
    public const string DefaultName = "Acre";
    public const string DefaultColor = "#0f766e";
    public const string Logo = "logo";
    public const string DarkLogo = "logo-dark";
    public const string Icon = "icon";
    /// <summary>PNG or JPEG logos for mails, which cannot show SVG; the page logo is used when they are missing.</summary>
    public const string MailLogo = "mail-logo";
    public const string MailDarkLogo = "mail-logo-dark";
    public static readonly IReadOnlyList<string> AssetKinds = [Logo, DarkLogo, Icon, MailLogo, MailDarkLogo];
    public static readonly IReadOnlyList<string> MailAssetKinds = [MailLogo, MailDarkLogo];
    public static readonly IReadOnlyList<string> Bases = ["neutral", "slate", "gray", "zinc", "stone", "mist"];
    public static readonly IReadOnlyList<string> Fonts = ["inter", "system", "serif", "mono"];
    public static readonly IReadOnlyList<string> Radii = ["sharp", "default", "round"];
    public static readonly IReadOnlyList<string> Swatches =
        ["#0f766e", "#0891b2", "#2563eb", "#4f46e5", "#7c3aed", "#c026d3", "#db2777", "#dc2626", "#ea580c", "#ca8a04", "#16a34a", "#334155"];

    public static Brand Default { get; } = new(DefaultName, DefaultColor, "neutral", "inter", "default", null, 0, new HashSet<string>());

    public bool HasLogo => Assets.Contains(Logo);
    public bool HasDarkLogo => Assets.Contains(DarkLogo);
    public bool HasIcon => Assets.Contains(Icon);
    public bool IsCustomized => Name != DefaultName || Color != DefaultColor || Assets.Count != 0 || Base != "neutral"
                                || Font != "inter" || Radius != "default";

    /// <summary>The letter shown in the generated mark when no icon is uploaded.</summary>
    public string Initial
    {
        get
        {
            var first = Name.Trim().EnumerateRunes().FirstOrDefault(Rune.IsLetterOrDigit);
            return first == default ? "A" : first.ToString().ToUpper(CultureInfo.InvariantCulture);
        }
    }

    public string AssetUrl(string kind) => $"/brand/{kind}?v={Version}";

    public static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF") is false;

    /// <summary>The stylesheet that applies the colour, radius and font on top of the component library.</summary>
    public string ThemeCss()
    {
        var color = IsColor(Color) ? Color.ToLowerInvariant() : DefaultColor;
        var r = Convert.ToInt32(color[1..3], 16);
        var g = Convert.ToInt32(color[3..5], 16);
        var b = Convert.ToInt32(color[5..7], 16);
        var scale = Radius switch { "sharp" => "0", "round" => "1.75", _ => "1" };
        var font = Font switch
        {
            "system" => "system-ui, -apple-system, \"Segoe UI\", Roboto, \"Helvetica Neue\", sans-serif",
            "serif" => "\"Iowan Old Style\", \"Palatino Linotype\", Palatino, Georgia, serif",
            "mono" => "ui-monospace, \"SF Mono\", \"Cascadia Code\", Menlo, Consolas, monospace",
            _ => "\"Inter Variable\", system-ui, -apple-system, \"Segoe UI\", Roboto, sans-serif"
        };
        return $$"""
            :root, [data-bs-theme] {
              --tblr-primary: {{color}};
              --tblr-primary-rgb: {{r}}, {{g}}, {{b}};
              --tblr-brand: {{color}};
              --tblr-border-radius-scale: {{scale}};
              --tblr-border-radius: calc(6px * {{scale}});
              --tblr-border-radius-sm: calc(4px * {{scale}});
              --tblr-border-radius-lg: calc(8px * {{scale}});
              --tblr-border-radius-xl: calc(1rem * {{scale}});
              --tblr-font-sans-serif: {{font}};
              --tblr-body-font-family: {{font}};
            }

            """;
    }

    /// <summary>A square icon with the initial on the brand colour, used as favicon until an icon is uploaded.</summary>
    public string GeneratedIcon() =>
        $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="{(IsColor(Color) ? Color : DefaultColor)}"/><text x="32" y="43" font-family="system-ui,-apple-system,Segoe UI,Roboto,sans-serif" font-size="32" font-weight="700" fill="#fff" text-anchor="middle">{WebUtility.HtmlEncode(Initial)}</text></svg>""";
}
