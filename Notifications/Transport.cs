using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Acre.Notifications;

/// <summary>A message to send: the plain-text body, and optionally an HTML alternative with an inline logo.</summary>
public sealed record MailMessageText(string Subject, string Body, string? Html = null, MailImage? Logo = null, MailImage? DarkLogo = null);

public interface IMailTransport
{
    Task SendAsync(Settings settings, string recipient, MailMessageText message, CancellationToken ct);
}

/// <summary>A failed attempt to send. Its message is an encoded <see cref="Msg"/> so stored diagnostics stay localizable.</summary>
public sealed class MailFailure(Msg message, bool permanent, bool recipientRejected = false) : Exception(message.Encode())
{
    public bool Permanent { get; } = permanent;
    public bool RecipientRejected { get; } = recipientRejected;
}

public sealed class SmtpTransport(SecretBox secrets, TrustStore trust) : IMailTransport
{
    internal static MimeEntity Compose(MailMessageText text)
    {
        if (text.Html is null)
            return new TextPart("plain") { Text = text.Body };
        var builder = new BodyBuilder { TextBody = text.Body, HtmlBody = text.Html };
        foreach (var logo in new[] { text.Logo, text.DarkLogo }.OfType<MailImage>())
        {
            var image = builder.LinkedResources.Add(logo.ContentId + Extension(logo.ContentType), logo.Data, ContentType.Parse(logo.ContentType));
            image.ContentId = logo.ContentId;
        }
        return builder.ToMessageBody();
    }

    internal static string Extension(string contentType) => contentType switch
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
        var plaintext = settings.SmtpSecurity == SmtpSecurity.None;
        if (plaintext && !string.IsNullOrWhiteSpace(settings.SmtpUser))
            throw new MailFailure(new Msg("err.smtp-plaintext-credentials"), true);
        var startTls = settings.SmtpSecurity == SmtpSecurity.StartTls;
        using var client = new SmtpClient();
        // A certificate the server presents but that fails validation is a configuration problem; other
        // handshake failures (a reset, a server restart mid-negotiation) are worth retrying.
        Msg? certificateProblem = null;
        client.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            if (trust.Accepts(certificate, chain, errors))
                return true;
            certificateProblem = TrustStore.Problem(settings.SmtpHost!, certificate, errors) ?? new Msg("mail.tls-certificate");
            return false;
        };
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(20));
        var stop = timer.Token;
        var message = Build(settings, sender, destination, text);
        try
        {
            await client.ConnectAsync(settings.SmtpHost, settings.SmtpPort,
                plaintext ? SecureSocketOptions.None : startTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect, stop);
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
        catch (SslHandshakeException e)
        {
            throw certificateProblem is not null
                ? new MailFailure(certificateProblem, true)
                : HandshakeFailure(settings, Innermost(e));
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
            // STARTTLS against a port that expects TLS right away leaves both sides waiting.
            throw new MailFailure(new Msg(startTls && settings.SmtpPort == 465 ? "mail.timeout-starttls" : "mail.timeout"), false);
        }
        catch (NotSupportedException) when (startTls)
        {
            throw new MailFailure(new Msg("mail.starttls-unsupported", settings.SmtpPort), true);
        }
        catch (SocketException e)
        {
            throw new MailFailure(SocketProblem(settings, e), false);
        }
        catch (Exception e) when (e is IOException or SmtpProtocolException or NotSupportedException or ArgumentException)
        {
            throw new MailFailure(new Msg("mail.connection-failed-detail", Detail(Innermost(e))), false);
        }
    }

    internal static MimeMessage Build(Settings settings, MailboxAddress sender, MailboxAddress destination, MailMessageText text)
    {
        var from = new MailboxAddress(string.IsNullOrWhiteSpace(settings.SmtpSenderName) ? settings.BrandName : settings.SmtpSenderName,
            sender.Address);
        var message = new MimeMessage { Subject = text.Subject, Body = Compose(text) };
        message.From.Add(from);
        message.To.Add(destination);
        return message;
    }

    /// <summary>A handshake that failed before any certificate was checked: usually the wrong mode for the port, or old TLS.</summary>
    internal static MailFailure HandshakeFailure(Settings settings, Exception cause)
    {
        var detail = cause.Message;
        bool Has(string text) => detail.Contains(text, StringComparison.OrdinalIgnoreCase);
        // OpenSSL's words, and .NET's own when it reads the server's plain-text greeting as a TLS record.
        if (settings.SmtpSecurity == SmtpSecurity.Implicit && (Has("wrong version number") || Has("packet length too long") || Has("record layer failure")
            || Has("corrupted frame") || Has("frame size")))
            return new MailFailure(new Msg("mail.tls-mode", settings.SmtpPort), true);
        if (Has("unsupported protocol") || Has("protocol version") || Has("no protocols available") || Has("version too low"))
            return new MailFailure(new Msg("mail.tls-version"), true);
        if (Has("handshake failure") || Has("no shared cipher") || Has("no cipher"))
            return new MailFailure(new Msg("mail.tls-cipher"), true);
        return new MailFailure(new Msg("mail.tls-failed-detail", Detail(cause)), false);
    }

    private static Msg SocketProblem(Settings settings, SocketException e) => e.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new Msg("mail.dns", settings.SmtpHost!),
        SocketError.ConnectionRefused => new Msg("mail.refused", settings.SmtpHost!, settings.SmtpPort),
        SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable
            => new Msg("mail.unreachable", settings.SmtpHost!, settings.SmtpPort),
        _ => new Msg("mail.connection-failed-detail", Detail(e))
    };

    private static Exception Innermost(Exception e)
    {
        while (e.InnerException is not null)
            e = e.InnerException;
        return e;
    }

    /// <summary>The technical reason, short enough to show and store.</summary>
    private static string Detail(Exception e)
    {
        var text = string.Join(' ', e.Message.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }
}
