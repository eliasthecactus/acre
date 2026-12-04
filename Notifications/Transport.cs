using System.Net.Security;
using System.Security.Cryptography;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Acre.Notifications;

/// <summary>A message to send: the plain-text body, and optionally an HTML alternative with an inline logo.</summary>
public sealed record MailMessageText(string Subject, string Body, string? Html = null, MailImage? Logo = null);

public interface IMailTransport
{
    Task SendAsync(Settings settings, string recipient, MailMessageText message, CancellationToken ct);
}

/// <summary>A failed SMTP attempt. Its message is an encoded <see cref="Msg"/> so stored diagnostics stay localizable.</summary>
public sealed class MailFailure(Msg message, bool permanent, bool recipientRejected = false) : Exception(message.Encode())
{
    public bool Permanent { get; } = permanent;
    public bool RecipientRejected { get; } = recipientRejected;
}

public sealed class SmtpTransport(SecretBox secrets) : IMailTransport
{
    internal static MimeEntity Compose(MailMessageText text)
    {
        if (text.Html is null)
            return new TextPart("plain") { Text = text.Body };
        var builder = new BodyBuilder { TextBody = text.Body, HtmlBody = text.Html };
        if (text.Logo is { } logo)
        {
            var image = builder.LinkedResources.Add("logo" + Extension(logo.ContentType), logo.Data, ContentType.Parse(logo.ContentType));
            image.ContentId = logo.ContentId;
        }
        return builder.ToMessageBody();
    }

    private static string Extension(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        _ => ""
    };

    public async Task SendAsync(Settings settings, string recipient, MailMessageText text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.SmtpHost) || !Input.TryMailbox(settings.SmtpSender, out var sender))
            throw new MailFailure(new Msg("mail.not-configured"), true);
        if (!Input.TryMailbox(recipient, out var destination))
            throw new MailFailure(new Msg("mail.recipient-unusable"), true, true);
        using var client = new SmtpClient();
        // A certificate the server presents but that fails validation is a configuration problem; other
        // handshake failures (a reset, a server restart mid-negotiation) are worth retrying.
        var certificateRejected = false;
        client.ServerCertificateValidationCallback = (_, _, _, errors) =>
        {
            if (errors == SslPolicyErrors.None)
                return true;
            certificateRejected = true;
            return false;
        };
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(20));
        var stop = timer.Token;
        var message = new MimeMessage { Subject = text.Subject, Body = Compose(text) };
        message.From.Add(sender);
        message.To.Add(destination);
        try
        {
            await client.ConnectAsync(settings.SmtpHost, settings.SmtpPort,
                settings.SmtpStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect, stop);
            if (!string.IsNullOrWhiteSpace(settings.SmtpUser))
                await client.AuthenticateAsync(secrets.Unprotect(settings.SmtpUser), secrets.Unprotect(settings.SmtpSecret ?? ""), stop);
            await client.SendAsync(message, stop);
            // Acceptance is final even if the connection closes before QUIT.
        }
        catch (SmtpCommandException e)
        {
            var permanent = (int)e.StatusCode >= 500;
            throw new MailFailure(new Msg("mail.rejected", (int)e.StatusCode), permanent,
                permanent && e.ErrorCode == SmtpErrorCode.RecipientNotAccepted);
        }
        catch (SslHandshakeException)
        {
            throw certificateRejected
                ? new MailFailure(new Msg("mail.tls-certificate"), true)
                : new MailFailure(new Msg("mail.tls-failed"), false);
        }
        catch (AuthenticationException)
        {
            throw new MailFailure(new Msg("mail.auth-failed"), true);
        }
        catch (CryptographicException)
        {
            throw new MailFailure(new Msg("mail.secret-unreadable"), true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MailFailure(new Msg("mail.timeout"), false);
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or SmtpProtocolException or NotSupportedException or ArgumentException)
        {
            throw new MailFailure(new Msg("mail.connection-failed"), false);
        }
    }
}
