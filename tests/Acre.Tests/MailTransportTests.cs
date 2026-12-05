using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Acre.Data;
using Acre.Notifications;
using MimeKit;
using Xunit;

namespace Acre.Tests;

public sealed class MailTransportTests
{
    private static readonly MailMessageText Text = new("Subject", "Body");
    private static readonly MailboxAddress Sender = MailboxAddress.Parse("acre@example.test");
    private static readonly MailboxAddress Recipient = MailboxAddress.Parse("owner@example.test");

    [Fact]
    public void Sender_name_is_used_in_the_from_header()
    {
        var settings = new Settings { BrandName = "Contoso Access Reviews", SmtpSenderName = "IT Security" };
        var from = Assert.Single(SmtpTransport.Build(settings, Sender, Recipient, Text).From.Mailboxes);
        Assert.Equal("IT Security", from.Name);
        Assert.Equal("acre@example.test", from.Address);
    }

    [Fact]
    public void Application_name_is_the_default_sender_name()
    {
        var settings = new Settings { BrandName = "Contoso Access Reviews" };
        var message = SmtpTransport.Build(settings, Sender, Recipient, Text);
        Assert.Equal("Contoso Access Reviews", Assert.Single(message.From.Mailboxes).Name);
        Assert.Equal("owner@example.test", Assert.Single(message.To.Mailboxes).Address);
    }

    [Fact]
    public async Task Unencrypted_transport_never_sends_credentials()
    {
        var settings = new Settings
        {
            SmtpHost = "relay.example.test", SmtpPort = 25, SmtpSecurity = SmtpSecurity.None,
            SmtpSender = "acre@example.test", SmtpUser = "protected-user", SmtpSecret = "protected-secret"
        };
        var transport = new SmtpTransport(null!, new Acre.Certificates.TrustStore());
        var failure = await Assert.ThrowsAsync<MailFailure>(() => transport.SendAsync(settings, "owner@example.test", Text, CancellationToken.None));
        Assert.True(failure.Permanent);
        Assert.True(Acre.Localization.Msg.TryDecode(failure.Message, out var message));
        Assert.Equal("err.smtp-plaintext-credentials", message!.Key);
    }

    [Theory]
    [InlineData(false, 587, "error:0A00010B:SSL routines::wrong version number", "mail.tls-mode")]
    [InlineData(false, 25, "error:0A0000C6:SSL routines::packet length too long", "mail.tls-mode")]
    [InlineData(false, 587, "Cannot determine the frame size or a corrupted frame was received.", "mail.tls-mode")]
    [InlineData(true, 587, "error:0A000102:SSL routines::unsupported protocol", "mail.tls-version")]
    [InlineData(false, 465, "error:0A00042E:SSL routines::tlsv1 alert protocol version", "mail.tls-version")]
    [InlineData(true, 587, "error:0A000410:SSL routines::sslv3 alert handshake failure", "mail.tls-cipher")]
    [InlineData(true, 587, "Connection reset by peer", "mail.tls-failed-detail")]
    public void Handshake_failures_name_their_cause(bool startTls, int port, string cause, string key)
    {
        var settings = new Settings { SmtpHost = "relay.example.test", SmtpPort = port, SmtpSecurity = startTls ? SmtpSecurity.StartTls : SmtpSecurity.Implicit };
        var failure = SmtpTransport.HandshakeFailure(settings, new AuthenticationException(cause));
        Assert.True(Acre.Localization.Msg.TryDecode(failure.Message, out var message));
        Assert.Equal(key, message!.Key);
    }

    [Fact]
    public void Certificate_problems_name_the_host_or_the_issuer()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=mail.example.test", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("mail.example.test");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        var mismatch = Acre.Certificates.TrustStore.Problem("10.0.0.25", certificate, SslPolicyErrors.RemoteCertificateNameMismatch);
        Assert.Equal("tls.name", mismatch!.Key);
        Assert.Equal(["10.0.0.25", "mail.example.test"], mismatch.Args);

        var untrusted = Acre.Certificates.TrustStore.Problem("mail.example.test", certificate, SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.Equal("tls.untrusted", untrusted!.Key);
        Assert.Null(Acre.Certificates.TrustStore.Problem("mail.example.test", null, SslPolicyErrors.RemoteCertificateNotAvailable));
    }
}
