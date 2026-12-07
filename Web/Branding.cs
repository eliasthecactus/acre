using System.Xml;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Web;

public sealed record MailDesignInput(string? Template, string? Header, string? SignatureDe, string? SignatureEn, string? Salutation);

public sealed record BrandInput(string? Name, string? Color, string? Base, string? Font, string? Radius, string? SupportEmail);

/// <summary>Changes to the organization's branding. Every change bumps the version so cached styles and images refresh.</summary>
public sealed class Branding(AcreDb db, AuditLog audit, SiteDefaults defaults, TimeProvider time)
{
    public const int MaxImageBytes = 1024 * 1024;

    public async Task<bool> SaveAsync(BrandInput input, string actor, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        var color = input.Color?.Trim().ToLowerInvariant();
        var support = string.IsNullOrWhiteSpace(input.SupportEmail) ? null : input.SupportEmail.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80)
            throw new UserError("err.brand-name");
        if (!Brand.IsColor(color))
            throw new UserError("err.brand-color");
        if (!Brand.Bases.Contains(input.Base) || !Brand.Fonts.Contains(input.Font) || !Brand.Radii.Contains(input.Radius))
            throw new UserError("err.brand-option");
        if (support is not null && !Input.IsMailbox(support))
            throw new UserError("err.support-mailbox");

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        var changed = settings.BrandName != name || settings.BrandColor != color || settings.BrandBase != input.Base
                      || settings.BrandFont != input.Font || settings.BrandRadius != input.Radius || settings.SupportEmail != support;
        if (!changed)
            return false;
        settings.BrandName = name;
        settings.BrandColor = color!;
        settings.BrandBase = input.Base!;
        settings.BrandFont = input.Font!;
        settings.BrandRadius = input.Radius!;
        settings.SupportEmail = support;
        settings.BrandVersion++;
        audit.Record(actor, "settings.branding.update", "organization");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        defaults.Invalidate();
        return true;
    }

    /// <summary>Saves the mail template, what the header shows and the closing lines. Mails already queued use it when they are sent.</summary>
    public async Task<bool> SaveMailAsync(MailDesignInput input, string actor, CancellationToken ct)
    {
        if (!MailDesign.Templates.Contains(input.Template) || !MailDesign.Headers.Contains(input.Header) ||
            !MailDesign.Salutations.Contains(input.Salutation))
            throw new UserError("err.brand-option");
        var de = Signature(input.SignatureDe);
        var en = Signature(input.SignatureEn);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.MailTemplate == input.Template && settings.MailHeader == input.Header && settings.MailSalutation == input.Salutation &&
            settings.MailSignatureDe == de && settings.MailSignatureEn == en)
            return false;
        settings.MailTemplate = input.Template!;
        settings.MailHeader = input.Header!;
        settings.MailSalutation = input.Salutation!;
        settings.MailSignatureDe = de;
        settings.MailSignatureEn = en;
        audit.Record(actor, "settings.mail-design.update", "organization");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Trimmed, with Unix line breaks and no blank lines at either end; null when empty.</summary>
    private static string? Signature(string? value)
    {
        var text = value?.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.Length > MailDesign.SignatureLength)
            throw new UserError("err.mail-signature", MailDesign.SignatureLength);
        return text;
    }

    public async Task UploadAsync(string kind, IFormFile? file, string actor, CancellationToken ct)
    {
        if (!Brand.AssetKinds.Contains(kind))
            throw new UserError("err.brand-option");
        if (file is null || file.Length == 0)
            throw new UserError("err.image-missing");
        if (file.Length > MaxImageBytes)
            throw new UserError("err.image-size", MaxImageBytes / 1024);
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var data = buffer.ToArray();
        var type = Sniff(data) ?? throw new UserError("err.image-type");
        // Many mail clients show neither SVG nor WebP.
        if (Brand.MailAssetKinds.Contains(kind) && type is not ("image/png" or "image/jpeg"))
            throw new UserError("err.mail-image-type");

        await using var tx = await db.WriteAsync(ct);
        var asset = await db.BrandAssets.SingleOrDefaultAsync(a => a.Kind == kind, ct);
        if (asset is null)
            db.BrandAssets.Add(asset = new BrandAsset { Kind = kind });
        asset.ContentType = type;
        asset.Data = data;
        asset.UpdatedAt = time.GetUtcNow();
        (await db.Settings.SingleAsync(ct)).BrandVersion++;
        audit.Record(actor, "settings.branding.image", kind);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        defaults.Invalidate();
    }

    public async Task<bool> RemoveAsync(string kind, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        if (await db.BrandAssets.SingleOrDefaultAsync(a => a.Kind == kind, ct) is not { } asset)
            return false;
        db.BrandAssets.Remove(asset);
        (await db.Settings.SingleAsync(ct)).BrandVersion++;
        audit.Record(actor, "settings.branding.image-remove", kind);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        defaults.Invalidate();
        return true;
    }

    /// <summary>The content type of a PNG, JPEG, WebP or script-free SVG image, or null for anything else.</summary>
    internal static string? Sniff(byte[] data)
    {
        ReadOnlySpan<byte> bytes = data;
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return "image/png";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return "image/jpeg";
        if (bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return IsSafeSvg(data) ? "image/svg+xml" : null;
    }

    private static bool IsSafeSvg(byte[] data)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data), settings);
            var root = true;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                if (root && (reader.LocalName != "svg" || reader.NamespaceURI != "http://www.w3.org/2000/svg"))
                    return false;
                root = false;
                if (reader.LocalName is "script" or "foreignObject" or "iframe" or "embed" or "object")
                    return false;
                while (reader.MoveToNextAttribute())
                {
                    var value = reader.Value.Trim();
                    if (reader.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (reader.LocalName == "href" && !value.StartsWith('#') && !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
            return !root;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
