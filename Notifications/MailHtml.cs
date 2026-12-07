using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Acre.Data;
using Acre.Web;
using Microsoft.EntityFrameworkCore;

namespace Acre.Notifications;

/// <summary>An inline image sent with the message and referenced as <c>cid:</c> from the HTML part.</summary>
public sealed record MailImage(byte[] Data, string ContentType, string ContentId = "brand-logo");

/// <summary>
/// What a message needs from the branding: the name, colour, support contact, the logos email clients can show, the
/// template, what the header shows and the closing lines per language.
/// </summary>
public sealed record MailBrand(string Name, string Color, string? SupportEmail, MailImage? Logo, MailImage? DarkLogo = null,
    string Template = MailDesign.Standard, string Header = MailDesign.HeaderLogo, string? SignatureDe = null, string? SignatureEn = null,
    string Salutation = MailDesign.SalutationFormal)
{
    public const string DarkLogoId = "brand-logo-dark";

    public static MailBrand Default { get; } = new(Brand.DefaultName, Brand.DefaultColor, null, null);

    public string? Signature(string language) => language == "de" ? SignatureDe : SignatureEn;

    /// <summary>
    /// Most email clients show neither SVG nor WebP, so only PNG and JPEG logos are sent: the mail logo, else the page logo,
    /// else the icon. Without one, the header shows the name.
    /// </summary>
    public static async Task<MailBrand> LoadAsync(AcreDb db, Settings settings, CancellationToken ct)
    {
        var assets = await db.BrandAssets.AsNoTracking()
            .Where(a => (a.ContentType == "image/png" || a.ContentType == "image/jpeg") &&
                (a.Kind == Brand.MailLogo || a.Kind == Brand.MailDarkLogo || a.Kind == Brand.Logo || a.Kind == Brand.DarkLogo || a.Kind == Brand.Icon))
            .ToDictionaryAsync(a => a.Kind, ct);
        var light = assets.GetValueOrDefault(Brand.MailLogo) ?? assets.GetValueOrDefault(Brand.Logo) ?? assets.GetValueOrDefault(Brand.Icon);
        // A dark variant only makes sense next to a light logo.
        var dark = light is null ? null : assets.GetValueOrDefault(Brand.MailDarkLogo) ?? assets.GetValueOrDefault(Brand.DarkLogo);
        return new MailBrand(settings.BrandName, Brand.IsColor(settings.BrandColor) ? settings.BrandColor : Brand.DefaultColor,
            settings.SupportEmail,
            light is null ? null : new MailImage(light.Data, light.ContentType),
            dark is null ? null : new MailImage(dark.Data, dark.ContentType, DarkLogoId),
            MailDesign.Templates.Contains(settings.MailTemplate) ? settings.MailTemplate : MailDesign.Standard,
            MailDesign.Headers.Contains(settings.MailHeader) ? settings.MailHeader : MailDesign.HeaderLogo,
            settings.MailSignatureDe, settings.MailSignatureEn,
            MailDesign.Salutations.Contains(settings.MailSalutation) ? settings.MailSalutation : MailDesign.SalutationFormal);
    }
}

/// <summary>
/// Builds the HTML part of a message: table layout and inline styles, which is what email clients render reliably. The
/// inline styles are the light design; a style block switches clients that support it (Apple Mail, Outlook on the web,
/// the new Outlook, Outlook for Mac and mobile) to a dark design and the dark logo. Classic Outlook for Windows recolours
/// mails itself, so the light design avoids what does not survive that: logos without a frame and borderless buttons.
/// </summary>
internal sealed class MailHtml(MailBrand brand, string language, string? greeting = null, string? closing = null)
{
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    // Classic Outlook takes only the first font of a list and falls back to Times New Roman when it lacks it.
    private const string OutlookFont = "<!--[if mso]><style>body,table,td,p,a,li,h1,span{font-family:'Segoe UI',Arial,sans-serif!important}</style><![endif]-->";
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(System.Text.Unicode.UnicodeRanges.All);
    private readonly StringBuilder body = new();
    private string? heading;

    // Light colours (inline) and their dark counterparts (style block).
    private const string Page = "#f1f3f7", Card = "#ffffff", Border = "#e3e6eb", Line = "#eef0f3", Ink = "#182433", Muted = "#5b6573",
        Box = "#f6f8fb", Foot = "#f8f9fb";
    private const string DarkPage = "#121417", DarkCard = "#1d2024", DarkBorder = "#33373e", DarkLine = "#2a2e34", DarkInk = "#e6e8eb",
        DarkMuted = "#a5acb8", DarkBox = "#262a30", DarkFoot = "#181b1f";

    /// <summary>The images the rendered HTML refers to; only these are sent.</summary>
    public MailImage? UsedLogo { get; private set; }
    public MailImage? UsedDarkLogo { get; private set; }

    private static string E(string value) => Encoder.Encode(value);
    private bool Plain => brand.Template == MailDesign.Plain;
    private bool Bold => brand.Template == MailDesign.Bold;

    /// <summary>The title of the message; where it goes depends on the template.</summary>
    public void Heading(string value) => heading = value;

    public void Paragraph(string value) =>
        body.Append($"""<p class="x-tx" style="font-family:{Font};margin:0 0 16px;font-size:15px;line-height:24px;color:{Ink}">{E(value)}</p>""");

    public void Small(string value) =>
        body.Append($"""<p class="x-mu" style="font-family:{Font};margin:0 0 12px;font-size:13px;line-height:20px;color:{Muted};word-break:break-word;white-space:pre-line">{E(value)}</p>""");

    public void Facts(IEnumerable<string> facts)
    {
        if (Plain)
        {
            body.Append("""<ul style="margin:0 0 20px;padding:0 0 0 20px">""");
            foreach (var fact in facts)
                body.Append($"""<li class="x-tx" style="font-family:{Font};margin:0 0 4px;font-size:15px;line-height:22px;color:{Ink}">{E(fact)}</li>""");
            body.Append("</ul>");
            return;
        }
        var accent = Bold ? $"border-left:4px solid {brand.Color};" : "";
        body.Append($"""<table role="presentation" width="100%" cellpadding="0" cellspacing="0" class="x-box" style="margin:0 0 24px;background:{Box};border-radius:8px;{accent}"><tr><td style="padding:14px 20px">""");
        foreach (var fact in facts)
            body.Append($"""<p class="x-tx" style="font-family:{Font};margin:0 0 6px;font-size:14px;line-height:22px;color:{Ink}">{E(fact)}</p>""");
        body.Append("</td></tr></table>");
    }

    public void Links(IEnumerable<(string Text, string Url)> items)
    {
        body.Append("""<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 24px">""");
        foreach (var (text, url) in items)
            body.Append($"""<tr><td class="x-line" style="font-family:{Font};padding:10px 0;border-bottom:1px solid {Line};font-size:14px;line-height:22px"><a class="x-ac" href="{E(url)}" style="font-family:{Font};color:{brand.Color};text-decoration:none">{E(text)}</a></td></tr>""");
        body.Append("</table>");
    }

    public void Button(string label, string url)
    {
        if (Plain)
        {
            body.Append($"""<p style="font-family:{Font};margin:4px 0 20px;font-size:15px;line-height:24px"><a class="x-ac" href="{E(url)}" style="font-family:{Font};color:{brand.Color};font-weight:600;text-decoration:underline">{E(label)} &#8594;</a></p>""");
            return;
        }
        var width = Bold ? " width=\"100%\"" : "";
        // The border keeps the button visible when a client recolours the background.
        body.Append($"""<table role="presentation" cellpadding="0" cellspacing="0"{width} style="margin:8px 0 24px"><tr><td align="center" style="border-radius:8px;background:{brand.Color};border:1px solid {brand.Color}"><a href="{E(url)}" style="font-family:{Font};display:{(Bold ? "block" : "inline-block")};padding:12px 22px;font-size:15px;font-weight:600;color:{Foreground(brand.Color)};text-decoration:none;border-radius:8px">{E(label)}</a></td></tr></table>""");
    }

    /// <summary>The whole document. <paramref name="forceDark"/> applies the dark design unconditionally, for the preview.</summary>
    public string Render(string title, string? note, string? support, bool forceDark = false)
    {
        if (greeting is not null && !Plain)
            body.Insert(0, $"""<p class="x-tx" style="font-family:{Font};margin:0 0 16px;font-size:15px;line-height:24px;color:{Ink}">{E(greeting)}</p>""");
        var signature = brand.Signature(language);
        if (signature is not null && !Plain)
            body.Append($"""<p class="x-tx" style="font-family:{Font};margin:8px 0 0;font-size:15px;line-height:24px;color:{Ink};white-space:pre-line">{E(signature)}</p>""");
        if (Plain)
            body.Append($"""<p class="x-tx" style="font-family:{Font};margin:8px 0 0;font-size:15px;line-height:24px;color:{Ink};white-space:pre-line">{E(signature ?? (closing is null ? brand.Name : closing + "\n" + brand.Name))}</p>""");

        var footer = new StringBuilder();
        if (note is not null)
            footer.Append($"""<p style="font-family:{Font};margin:0 0 6px">{E(note)}</p>""");
        if (support is not null)
            footer.Append($"""<p style="font-family:{Font};margin:0 0 6px">{E(support)}</p>""");
        if (!Plain)
            footer.Append($"""<p style="font-family:{Font};margin:0">{E(brand.Name)}</p>""");

        var content = Bold ? BoldLayout(footer.ToString()) : Plain ? PlainLayout(footer.ToString()) : StandardLayout(footer.ToString());
        var background = Plain ? Card : Page;
        return $"""
            <!doctype html>
            <html lang="{language}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="color-scheme" content="{(forceDark ? "dark" : "light dark")}"><meta name="supported-color-schemes" content="light dark"><title>{E(title)}</title>
            <style>{Styles(forceDark)}</style>
            {OutlookFont}</head>
            <body class="{(Plain ? "x-card" : "x-page")}" style="margin:0;padding:0;background:{background}">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" class="{(Plain ? "x-card" : "x-page")}" style="background:{background}"><tr><td align="center" style="padding:{(Plain ? "24px 16px" : "32px 12px")}">
            {content}
            </td></tr></table></body></html>
            """;
    }

    private string StandardLayout(string footer)
    {
        var title = heading is null ? "" : TitleHtml(20, Ink, "x-tx");
        return $"""
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" class="x-card" style="max-width:580px;background:{Card};border:1px solid {Border};border-radius:12px;font-family:{Font}">
            <tr><td class="x-line" style="padding:20px 32px;border-bottom:1px solid {Line}">{Header(onBrand: false)}</td></tr>
            <tr><td style="padding:32px">{title}{body}</td></tr>
            <tr><td class="x-foot x-mu x-line" style="font-family:{Font};padding:18px 32px;background:{Foot};border-top:1px solid {Line};border-radius:0 0 12px 12px;font-size:12px;line-height:18px;color:{Muted}">{footer}</td></tr>
            </table>
            """;
    }

    private string BoldLayout(string footer)
    {
        var ink = Foreground(brand.Color);
        var title = heading is null ? "" : $"""<h1 style="font-family:{Font};margin:16px 0 0;font-size:22px;line-height:30px;font-weight:700;color:{ink}">{E(heading)}</h1>""";
        return $"""
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" class="x-card" style="max-width:580px;background:{Card};border-radius:12px;font-family:{Font}">
            <tr><td style="padding:24px 32px;background:{brand.Color};border-radius:12px 12px 0 0">{Header(onBrand: true)}{title}</td></tr>
            <tr><td style="padding:28px 32px 8px">{body}</td></tr>
            <tr><td class="x-box x-mu" style="font-family:{Font};padding:18px 32px;background:{Box};border-radius:0 0 12px 12px;font-size:12px;line-height:18px;color:{Muted}">{footer}</td></tr>
            </table>
            """;
    }

    private string PlainLayout(string footer)
    {
        // A letter: the subject is already in the inbox, so the text opens with the greeting instead of a title.
        var title = greeting is null ? "" : $"""<p class="x-tx" style="font-family:{Font};margin:0 0 16px;font-size:15px;line-height:24px;color:{Ink}">{E(greeting)}</p>""";
        var trailer = footer.Length == 0 ? "" :
            $"""<tr><td class="x-mu x-line" style="font-family:{Font};padding:16px 0 0;border-top:1px solid {Line};font-size:12px;line-height:18px;color:{Muted}">{footer}</td></tr>""";
        return $"""
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:600px;font-family:{Font}">
            <tr><td align="left" style="padding:0 0 24px">{Header(onBrand: false, small: true)}</td></tr>
            <tr><td align="left" style="padding:0 0 24px">{title}{body}</td></tr>
            {trailer}
            </table>
            """;
    }

    private string TitleHtml(int size, string color, string css) =>
        $"""<h1 class="{css}" style="font-family:{Font};margin:0 0 16px;font-size:{size}px;line-height:{size + 8}px;font-weight:600;color:{color}">{E(heading!)}</h1>""";

    /// <summary>
    /// The logo, the name or both. On the brand band of the bold template the dark logo (made for dark backgrounds) is used
    /// when the band is dark; elsewhere the dark logo replaces the light one in dark mode.
    /// </summary>
    private string Header(bool onBrand, bool small = false)
    {
        var height = small ? 32 : 40;
        var showLogo = brand.Header != MailDesign.HeaderName && brand.Logo is not null;
        var showName = brand.Header != MailDesign.HeaderLogo || !showLogo;
        var nameColor = onBrand ? Foreground(brand.Color) : Ink;
        var name = $"""<span class="{(onBrand ? "" : "x-tx")}" style="font-size:{(small ? 15 : 17)}px;line-height:24px;font-weight:600;color:{nameColor};font-family:{Font}">{E(brand.Name)}</span>""";

        if (!showLogo)
        {
            var initial = $"""<td width="32" height="32" align="center" style="background:{(onBrand ? Foreground(brand.Color) : brand.Color)};border-radius:8px;color:{(onBrand ? brand.Color : Foreground(brand.Color))};font-weight:700;font-size:16px;font-family:{Font}">{E(Initial(brand.Name))}</td>""";
            return $"""<table role="presentation" cellpadding="0" cellspacing="0"><tr>{initial}<td style="padding-left:10px">{name}</td></tr></table>""";
        }

        string logo;
        if (onBrand)
        {
            var image = Foreground(brand.Color) == "#ffffff" && brand.DarkLogo is { } dark ? dark : brand.Logo!;
            if (image == brand.DarkLogo)
                UsedDarkLogo = image;
            else
                UsedLogo = image;
            logo = Img(image, height, "");
        }
        else
        {
            UsedLogo = brand.Logo;
            logo = Img(brand.Logo!, height, "x-lgt");
            if (brand.DarkLogo is { } dark)
            {
                UsedDarkLogo = dark;
                logo += $"""<div class="x-ldk" style="display:none;mso-hide:all;max-height:0;overflow:hidden">{Img(dark, height, "")}</div>""";
            }
        }
        // Without a dark logo the light one keeps a light frame in dark mode, so dark lettering stays readable.
        var frame = brand.DarkLogo is null && !onBrand ? " class=\"x-frame\"" : "";
        var cell = $"""<td{frame} style="padding:0">{logo}</td>""";
        return showName
            ? $"""<table role="presentation" cellpadding="0" cellspacing="0"><tr>{cell}<td style="padding-left:12px">{name}</td></tr></table>"""
            : $"""<table role="presentation" cellpadding="0" cellspacing="0"><tr>{cell}</tr></table>""";
    }

    private string Img(MailImage image, int height, string css) =>
        $"""<img class="{css}" src="cid:{image.ContentId}" alt="{E(brand.Name)}" height="{height}" style="display:block;height:{height}px;width:auto;max-width:220px;border:0;outline:none;text-decoration:none">""";

    private string Styles(bool forceDark)
    {
        var accent = Lighten(brand.Color, 0.45);
        var rules = $$"""
            .x-page{background:{{DarkPage}}!important}
            .x-card{background:{{DarkCard}}!important;border-color:{{DarkBorder}}!important}
            .x-line{border-color:{{DarkLine}}!important}
            .x-box{background:{{DarkBox}}!important}
            .x-foot{background:{{DarkFoot}}!important}
            .x-tx{color:{{DarkInk}}!important}
            .x-mu{color:{{DarkMuted}}!important}
            .x-ac{color:{{accent}}!important}
            .x-frame{background:#ffffff!important;border-radius:6px!important;padding:4px 8px!important}
            .x-lgt{display:none!important}
            .x-ldk{display:block!important;max-height:none!important;overflow:visible!important}
            """;
        // Outlook on the web marks dark mode with these attributes instead of the media query.
        var outlook = string.Join("", rules.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(rule => (rule.Contains("background", StringComparison.Ordinal) ? "[data-ogsb] " : "[data-ogsc] ") + rule));
        var root = ":root{color-scheme:light dark;supported-color-schemes:light dark}";
        return forceDark
            ? root + rules.Replace("\n", "", StringComparison.Ordinal)
            : root + "@media (prefers-color-scheme:dark){" + rules.Replace("\n", "", StringComparison.Ordinal) + "}" + outlook;
    }

    private static string Initial(string name) =>
        name.Trim().EnumerateRunes().FirstOrDefault(Rune.IsLetterOrDigit) is var rune && rune != default
            ? rune.ToString().ToUpper(CultureInfo.InvariantCulture) : "A";

    /// <summary>The colour mixed with white by <paramref name="amount"/>, for links on a dark background.</summary>
    internal static string Lighten(string color, double amount)
    {
        int Mix(int start) => (int)Math.Round(int.Parse(color.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * (1 - amount) + 255 * amount);
        return string.Create(CultureInfo.InvariantCulture, $"#{Mix(1):x2}{Mix(3):x2}{Mix(5):x2}");
    }

    /// <summary>White or near-black text, whichever reads better on the brand colour.</summary>
    internal static string Foreground(string color)
    {
        static double Channel(string hex)
        {
            var c = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Channel(color[1..3]) + 0.7152 * Channel(color[3..5]) + 0.0722 * Channel(color[5..7]);
        return luminance > 0.45 ? "#182433" : "#ffffff";
    }
}
