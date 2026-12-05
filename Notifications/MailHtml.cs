using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Acre.Data;
using Acre.Web;
using Microsoft.EntityFrameworkCore;

namespace Acre.Notifications;

/// <summary>An inline image sent with the message and referenced as <c>cid:</c> from the HTML part.</summary>
public sealed record MailImage(byte[] Data, string ContentType, string ContentId = "brand-logo");

/// <summary>What a message needs from the branding: the name, colour, support contact and a logo email clients can show.</summary>
public sealed record MailBrand(string Name, string Color, string? SupportEmail, MailImage? Logo)
{
    public static MailBrand Default { get; } = new(Brand.DefaultName, Brand.DefaultColor, null, null);

    /// <summary>Most email clients cannot show SVG, so only a raster logo is attached; otherwise the name is shown as text.</summary>
    public static async Task<MailBrand> LoadAsync(AcreDb db, Settings settings, CancellationToken ct)
    {
        var logo = await db.BrandAssets.AsNoTracking()
            .Where(a => (a.Kind == Brand.Logo || a.Kind == Brand.Icon) && a.ContentType != "image/svg+xml")
            .OrderBy(a => a.Kind == Brand.Logo ? 0 : 1)
            .FirstOrDefaultAsync(ct);
        return new MailBrand(settings.BrandName, Brand.IsColor(settings.BrandColor) ? settings.BrandColor : Brand.DefaultColor,
            settings.SupportEmail, logo is null ? null : new MailImage(logo.Data, logo.ContentType));
    }
}

/// <summary>Builds the HTML part of a message: table layout and inline styles, which is what email clients render reliably.</summary>
internal sealed class MailHtml(MailBrand brand, string language)
{
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(System.Text.Unicode.UnicodeRanges.All);
    private readonly StringBuilder body = new();

    private static string E(string value) => Encoder.Encode(value);

    public void Heading(string value) =>
        body.Append($"""<h1 style="margin:0 0 16px;font-size:20px;line-height:28px;font-weight:600;color:#182433">{E(value)}</h1>""");

    public void Paragraph(string value) =>
        body.Append($"""<p style="margin:0 0 16px;font-size:15px;line-height:24px;color:#182433">{E(value)}</p>""");

    public void Small(string value) =>
        body.Append($"""<p style="margin:0 0 12px;font-size:13px;line-height:20px;color:#5b6573;word-break:break-word;white-space:pre-line">{E(value)}</p>""");

    public void Facts(IEnumerable<string> facts)
    {
        body.Append("""<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 24px;background:#f6f8fb;border-radius:8px"><tr><td style="padding:16px 20px">""");
        foreach (var fact in facts)
            body.Append($"""<p style="margin:0 0 6px;font-size:14px;line-height:22px;color:#182433">{E(fact)}</p>""");
        body.Append("</td></tr></table>");
    }

    public void Links(IEnumerable<(string Text, string Url)> items)
    {
        body.Append("""<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 24px">""");
        foreach (var (text, url) in items)
            body.Append($"""<tr><td style="padding:10px 0;border-bottom:1px solid #eef0f3;font-size:14px;line-height:22px"><a href="{E(url)}" style="color:{brand.Color};text-decoration:none">{E(text)}</a></td></tr>""");
        body.Append("</table>");
    }

    public void Button(string label, string url) =>
        body.Append($"""<table role="presentation" cellpadding="0" cellspacing="0" style="margin:8px 0 24px"><tr><td style="border-radius:8px;background:{brand.Color}"><a href="{E(url)}" style="display:inline-block;padding:12px 22px;font-size:15px;font-weight:600;color:{Foreground(brand.Color)};text-decoration:none;border-radius:8px">{E(label)}</a></td></tr></table>""");

    public string Render(string title, string? note, string? support)
    {
        var header = brand.Logo is { } logo
            ? $"""<img src="cid:{logo.ContentId}" alt="{E(brand.Name)}" height="36" style="display:block;height:36px;max-width:220px;border:0">"""
            : $"""<table role="presentation" cellpadding="0" cellspacing="0"><tr><td width="32" height="32" align="center" style="background:{brand.Color};border-radius:8px;color:{Foreground(brand.Color)};font-weight:700;font-size:16px">{E(Initial(brand.Name))}</td><td style="padding-left:10px;font-size:16px;font-weight:600;color:#182433">{E(brand.Name)}</td></tr></table>""";
        var footer = new StringBuilder();
        if (note is not null)
            footer.Append($"""<p style="margin:0 0 6px">{E(note)}</p>""");
        if (support is not null)
            footer.Append($"""<p style="margin:0 0 6px">{E(support)}</p>""");
        footer.Append($"""<p style="margin:0">{E(brand.Name)}</p>""");
        return $"""
            <!doctype html>
            <html lang="{language}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light"><title>{E(title)}</title></head>
            <body style="margin:0;padding:0;background:#f1f3f7">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f1f3f7"><tr><td align="center" style="padding:32px 12px">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:580px;background:#ffffff;border:1px solid #e3e6eb;border-radius:12px;font-family:{Font}">
            <tr><td style="padding:22px 32px;border-bottom:1px solid #eef0f3">{header}</td></tr>
            <tr><td style="padding:32px">{body}</td></tr>
            <tr><td style="padding:18px 32px;background:#f8f9fb;border-top:1px solid #eef0f3;border-radius:0 0 12px 12px;font-size:12px;line-height:18px;color:#6b7280">{footer}</td></tr>
            </table></td></tr></table></body></html>
            """;
    }

    private static string Initial(string name) =>
        name.Trim().EnumerateRunes().FirstOrDefault(Rune.IsLetterOrDigit) is var rune && rune != default
            ? rune.ToString().ToUpper(CultureInfo.InvariantCulture) : "A";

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
