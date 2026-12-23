using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Notifications;

public sealed record SmtpInput(string? Host, int Port, SmtpSecurity Security, string? Sender, string? SenderName, string? User, string? Password,
    bool ClearCredentials);

/// <param name="Secret">The client secret, or the password of the certificate file; empty keeps the stored one.</param>
public sealed record ExchangeInput(string? TenantId, string? ClientId, string? CertificatePath, string? Secret, string? Mailbox);

/// <summary>How mail is sent (SMTP or Exchange Online) and its acceptance test to the fallback mailbox.</summary>
public sealed class SmtpSettings(AcreDb db, AlertService alerts, AuditLog audit, SecretBox secrets, IMailTransport mail,
    MailTemplates templates, Text text, TimeProvider clock)
{
    /// <summary>Saves the transport. Returns false when nothing changed.</summary>
    public async Task<bool> SaveAsync(SmtpInput input, string actor, CancellationToken ct)
    {
        var host = Optional(input.Host);
        var sender = Optional(input.Sender);
        var senderName = Optional(input.SenderName);
        var user = Optional(input.User);
        if (host is not null && Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new UserError("err.smtp-host");
        if (sender is not null && !Input.IsMailbox(sender))
            throw new UserError("err.smtp-sender");
        if (senderName is not null && (senderName.Length > MaxSenderName || senderName.Any(char.IsControl)))
            throw new UserError("err.smtp-sender-name", MaxSenderName);
        if (input.ClearCredentials && (user is not null || !string.IsNullOrEmpty(input.Password)))
            throw new UserError("err.smtp-credentials-both");

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        var hasUser = user is not null || settings.SmtpUser is not null;
        var hasPassword = !string.IsNullOrEmpty(input.Password) || settings.SmtpSecret is not null;
        if (!input.ClearCredentials && hasUser != hasPassword)
            throw new UserError("err.smtp-credentials-pair");
        // Credentials never travel unencrypted.
        if (input.Security == SmtpSecurity.None && !input.ClearCredentials && hasUser)
            throw new UserError("err.smtp-plaintext-credentials");
        if (!Enum.IsDefined(input.Security))
            throw new UserError("err.smtp-security");

        var protectedUser = input.ClearCredentials ? null : user is null ? settings.SmtpUser : secrets.Protect(user);
        var protectedPassword = input.ClearCredentials ? null
            : string.IsNullOrEmpty(input.Password) ? settings.SmtpSecret : secrets.Protect(input.Password);
        var changed = settings.MailRoute != MailRoute.Smtp || settings.SmtpHost != host || settings.SmtpPort != input.Port || settings.SmtpSecurity != input.Security ||
            settings.SmtpSender != sender || settings.SmtpUser != protectedUser || settings.SmtpSecret != protectedPassword;
        // The display name does not affect delivery, so changing it keeps the acceptance test.
        var renamed = settings.SmtpSenderName != senderName;
        if (renamed)
            settings.SmtpSenderName = senderName;
        if (changed)
        {
            settings.MailRoute = MailRoute.Smtp;
            settings.SmtpHost = host;
            settings.SmtpPort = input.Port;
            if (input.Security == SmtpSecurity.None && settings.SmtpSecurity != SmtpSecurity.None)
                audit.Record(actor, "smtp.plaintext.enable", "organization");
            settings.SmtpSecurity = input.Security;
            settings.SmtpSender = sender;
            settings.SmtpUser = protectedUser;
            settings.SmtpSecret = protectedPassword;
            await InvalidateTestAsync(settings, ct);
        }
        if (changed || renamed)
        {
            audit.Record(actor, "smtp.settings.update", "organization");
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return changed || renamed;
    }

    /// <summary>Saves Exchange Online as the way of sending. The SMTP settings stay stored. Returns false when nothing changed.</summary>
    public async Task<bool> SaveExchangeAsync(ExchangeInput input, string actor, CancellationToken ct)
    {
        var tenant = Guid.TryParse(Optional(input.TenantId), out var t) && t != Guid.Empty ? t.ToString("D") : throw new UserError("err.source-tenant");
        var client = Guid.TryParse(Optional(input.ClientId), out var c) && c != Guid.Empty ? c.ToString("D") : throw new UserError("err.source-client");
        var certificate = Optional(input.CertificatePath);
        var mailbox = Optional(input.Mailbox);
        if (certificate is not null && !Path.IsPathFullyQualified(certificate))
            throw new UserError("err.source-certificate");
        if (mailbox is null || !Input.IsMailbox(mailbox))
            throw new UserError("err.exchange-mailbox");

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        // A stored secret belongs to one application, or one certificate file.
        var other = settings.ExchangeTenantId != tenant || settings.ExchangeClientId != client || settings.ExchangeCertificatePath != certificate;
        var secret = !string.IsNullOrEmpty(input.Secret) ? secrets.Protect(input.Secret) : other ? null : settings.ExchangeSecret;
        if (certificate is null && secret is null)
            throw new UserError("err.exchange-secret");
        if (settings.MailRoute == MailRoute.ExchangeOnline && !other && settings.ExchangeSecret == secret && settings.ExchangeMailbox == mailbox)
            return false;
        settings.MailRoute = MailRoute.ExchangeOnline;
        settings.ExchangeTenantId = tenant;
        settings.ExchangeClientId = client;
        settings.ExchangeCertificatePath = certificate;
        settings.ExchangeSecret = secret;
        settings.ExchangeMailbox = mailbox;
        await InvalidateTestAsync(settings, ct);
        audit.Record(actor, "exchange.settings.update", "organization");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Sends a test to the fallback mailbox and records whether the server accepted it.</summary>
    public async Task<TestOutcome> TestAsync(string actor, CancellationToken ct) =>
        (await SendAsync(SampleKind.Test, null, null, actor, ct)).Outcome;

    /// <summary>
    /// Sends a test message or a sample of a real template. A test message to the fallback mailbox is the acceptance test that
    /// invitations wait for; anything else only reports whether the server accepted it.
    /// </summary>
    public async Task<(TestOutcome Outcome, Msg? Problem, string Recipient)> SendAsync(SampleKind kind, string? recipient, string? language,
        string actor, CancellationToken ct)
    {
        var candidate = await db.Settings.AsNoTracking().SingleAsync(ct);
        var to = string.IsNullOrWhiteSpace(recipient) ? candidate.FallbackEmail : recipient.Trim();
        if (!Input.IsMailbox(to))
            throw new UserError("err.mailbox");
        if (language is not null && Cultures.Normalize(language) is null)
            throw new UserError("err.language");
        var acceptance = kind == SampleKind.Test && string.Equals(to, candidate.FallbackEmail, StringComparison.OrdinalIgnoreCase);
        var f = SiteDefaults.For(candidate, language is null ? null : Cultures.Normalize(language));
        var brand = await MailBrand.LoadAsync(db, candidate, ct);
        var message = kind switch
        {
            SampleKind.Review => Sample(templates.Packet(await SamplePacketAsync(candidate, f, ct), f, brand), f),
            SampleKind.Reminder => Sample(templates.Packet(await SamplePacketAsync(candidate, f, ct) with
                { Kind = PacketMailKind.Reminder, Link = null, Deadline = clock.GetUtcNow().AddDays(2) }, f, brand), f),
            SampleKind.Fallback => Sample(templates.Packet(SampleFallback(candidate), f, brand), f),
            SampleKind.Digest => Sample(templates.Digest(await SampleAlertsAsync(ct), candidate.FallbackBaseUrl, f, brand), f),
            _ => templates.SmtpTest(f, brand)
        };

        Msg? problem = null;
        try
        {
            await mail.SendAsync(candidate, to, message, ct);
        }
        catch (MailFailure error)
        {
            problem = Msg.TryDecode(error.Message, out var decoded) ? decoded : new Msg("mail.connection-failed");
        }

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (acceptance)
        {
            if (!Signature(settings).Equals(Signature(candidate)))
                return (TestOutcome.Changed, problem, to);
            settings.SmtpTestedAt = problem is null ? clock.GetUtcNow() : null;
            await alerts.SetAsync(AlertService.SmtpTest, problem is null ? null : new Msg("alert.smtp-test", problem), "/Admin/Settings", ct);
        }
        audit.Record(actor, acceptance ? "smtp.test" : "smtp.sample", $"{kind.ToString().ToLowerInvariant()}:{to}", problem is null ? "ok" : "failed");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (problem is null ? TestOutcome.Accepted : TestOutcome.Failed, problem, to);
    }

    /// <summary>
    /// The HTML of a sample review mail for the settings preview, with the logos inlined as data URLs. The template and
    /// header may be ones not saved yet; <paramref name="dark"/> shows the dark design.
    /// </summary>
    public async Task<string> PreviewAsync(string? template, string? header, string? salutation, bool dark, string? language, CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        var f = SiteDefaults.For(settings, language is null ? null : Cultures.Normalize(language));
        var brand = await MailBrand.LoadAsync(db, settings, ct);
        brand = brand with
        {
            Template = MailDesign.Templates.Contains(template) ? template! : brand.Template,
            Header = MailDesign.Headers.Contains(header) ? header! : brand.Header,
            Salutation = MailDesign.Salutations.Contains(salutation) ? salutation! : brand.Salutation
        };
        var message = new MailTemplates(text) { PreviewDark = dark }.Packet(await SamplePacketAsync(settings, f, ct), f, brand);
        var html = message.Html!;
        // The dark logo first: its id starts with the light logo's.
        foreach (var image in new[] { message.DarkLogo, message.Logo }.OfType<MailImage>())
            html = html.Replace("cid:" + image.ContentId + "\"", $"data:{image.ContentType};base64,{Convert.ToBase64String(image.Data)}\"", StringComparison.Ordinal);
        return html;
    }

    private MailMessageText Sample(MailMessageText message, Formatting f) =>
        message with { Subject = text.Format(f, "mail.sample.subject", message.Subject) };

    private async Task<PacketMailContent> SamplePacketAsync(Settings settings, Formatting f, CancellationToken ct)
    {
        var source = await db.Sources.AsNoTracking().OrderBy(s => s.Id).Select(s => s.Name).FirstOrDefaultAsync(ct)
            ?? text.Format(f, "mail.sample.source");
        var rule = ScheduleRule.Read(settings.ScheduleJson);
        PacketMailGroup[] groups =
        [
            new(text.Format(f, "mail.sample.group"), source),
            new(text.Format(f, "mail.sample.group-2"), source),
            new(text.Format(f, "mail.sample.group-3"), source)
        ];
        return new PacketMailContent(PacketMailKind.Invitation, false, groups.Length, groups.Length, groups, null, rule.ResponseDays,
            settings.BaseUrl + "/Review", [], settings.BaseUrl,
            new MailRecipient(text.Format(f, "mail.sample.given-name"), text.Format(f, "mail.sample.surname"), null));
    }

    private static PacketMailContent SampleFallback(Settings settings) => new(PacketMailKind.Invitation, true, 42, 42, [], null, 7, null,
        [new PacketMailReason(OwnerReasons.Unowned, 37), new PacketMailReason(OwnerReasons.Disabled, 4), new PacketMailReason(OwnerReasons.Missing, 1)],
        settings.FallbackBaseUrl);

    private async Task<IReadOnlyList<Alert>> SampleAlertsAsync(CancellationToken ct)
    {
        var open = await db.Alerts.AsNoTracking().Where(a => a.ClearedAt == null).OrderByDescending(a => a.OpenedAt).Take(5).ToListAsync(ct);
        if (open.Count > 0)
            return open;
        var now = clock.GetUtcNow();
        return
        [
            new Alert { Key = "sample:unowned", Message = new Msg("alert.unowned", 3).Encode(), Link = "/Admin/Groups", OpenedAt = now },
            new Alert { Key = "sample:smtp", Message = new Msg("alert.smtp-retrying").Encode(), Link = "/Admin/Operations", OpenedAt = now }
        ];
    }

    /// <summary>A transport or fallback change needs a new test before invitations are sent. Call with the write lock held.</summary>
    public async Task InvalidateTestAsync(Settings settings, CancellationToken ct)
    {
        settings.SmtpTestedAt = null;
        await alerts.SetAsync(AlertService.SmtpTest, null, null, ct);
    }

    public const int MaxSenderName = 80;

    public enum TestOutcome { Accepted, Failed, Changed }

    public enum SampleKind { Test, Review, Reminder, Fallback, Digest }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Everything a test result depends on.</summary>
    private static object Signature(Settings s) => s.MailRoute == MailRoute.ExchangeOnline
        ? (s.FallbackEmail, s.ExchangeTenantId, s.ExchangeClientId, s.ExchangeCertificatePath, s.ExchangeSecret, s.ExchangeMailbox)
        : (s.FallbackEmail, s.SmtpHost, s.SmtpPort, s.SmtpSecurity, s.SmtpSender, s.SmtpUser, s.SmtpSecret);
}
