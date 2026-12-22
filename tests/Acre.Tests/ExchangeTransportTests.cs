using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>Sending through Exchange Online: what Microsoft gets, and what each of its answers means for the outbox.</summary>
public sealed class ExchangeTransportTests
{
    private const string Tenant = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", Client = "ffffffff-0000-1111-2222-333333333333", Recipient = "owner@example.test";
    private static readonly MailMessageText Mail = new("Übersicht", "plain", "<p>Grüezi <img src=\"cid:logo\"></p>", new MailImage([1, 2, 3], "image/png", "logo"));
    private readonly SecretBox secrets = new(new EphemeralDataProtectionProvider());
    private readonly Clock clock = new();
    private readonly FakeGraph graph = new();
    private readonly ExchangeTransport transport;

    public ExchangeTransportTests() =>
        transport = new ExchangeTransport(graph, new EntraConnector(graph, secrets, clock, new GraphThrottle(clock)), clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeGraph : HttpMessageHandler, IHttpClientFactory
    {
        public readonly Queue<Func<HttpResponseMessage>> Answers = new();
        public readonly List<(string Url, string? Token, string Body)> Sent = [];
        public readonly List<string> Logins = [];
        public HttpStatusCode Login = HttpStatusCode.OK;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                Logins.Add(request.RequestUri.AbsolutePath + "?" + body);
                return new(Login) { Content = new StringContent($$"""{"access_token":"token-{{Logins.Count}}","expires_in":3600}""") };
            }
            Sent.Add((request.RequestUri.AbsoluteUri, request.Headers.Authorization?.Parameter, body));
            return Answers.TryDequeue(out var answer) ? answer() : new(HttpStatusCode.Accepted);
        }
    }

    private static Func<HttpResponseMessage> Answer(HttpStatusCode status, string? code = null, int? retryAfter = null) => () =>
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(code is null ? "" : JsonSerializer.Serialize(new { error = new { code, message = "secret detail" } }), Encoding.UTF8) };
        if (retryAfter is { } seconds)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    };

    private Settings Settings() => new()
    {
        MailRoute = MailRoute.ExchangeOnline, ExchangeTenantId = Tenant, ExchangeClientId = Client, ExchangeMailbox = "acre@example.test",
        ExchangeSecret = secrets.Protect("client-secret")
    };

    private Task SendAsync(Settings settings, string to = Recipient) => transport.SendAsync(settings, to, Mail, CancellationToken.None);

    private async Task<(MailFailure Failure, Msg Message)> FailAsync(Settings settings, string to = Recipient)
    {
        var failure = await Assert.ThrowsAsync<MailFailure>(() => SendAsync(settings, to));
        Assert.True(Msg.TryDecode(failure.Message, out var message));
        return (failure, message!);
    }

    [Fact]
    public async Task A_mail_goes_out_as_the_mailbox_without_a_copy_in_sent_items()
    {
        var settings = Settings();
        await SendAsync(settings);
        await SendAsync(settings);
        Assert.Contains("client_secret=client-secret", Assert.Single(graph.Logins), StringComparison.Ordinal);
        Assert.StartsWith($"/{Tenant}/", graph.Logins[0], StringComparison.Ordinal);
        Assert.Equal(2, graph.Sent.Count);
        var (url, token, body) = graph.Sent[0];
        Assert.Equal("https://graph.microsoft.com/v1.0/users/acre%40example.test/sendMail", url);
        Assert.Equal("token-1", token);
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.GetProperty("saveToSentItems").GetBoolean());
        var message = json.RootElement.GetProperty("message");
        Assert.Equal("Übersicht", message.GetProperty("subject").GetString());
        Assert.Equal("HTML", message.GetProperty("body").GetProperty("contentType").GetString());
        Assert.Equal(Mail.Html, message.GetProperty("body").GetProperty("content").GetString());
        Assert.Equal(Recipient, Assert.Single(message.GetProperty("toRecipients").EnumerateArray()).GetProperty("emailAddress").GetProperty("address").GetString());
        var logo = Assert.Single(message.GetProperty("attachments").EnumerateArray());
        Assert.Equal(("#microsoft.graph.fileAttachment", "logo", true, "AQID"), (logo.GetProperty("@odata.type").GetString(),
            logo.GetProperty("contentId").GetString(), logo.GetProperty("isInline").GetBoolean(), logo.GetProperty("contentBytes").GetString()));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "ErrorInvalidUser", "exchange.mailbox-missing", true, false)]
    [InlineData(HttpStatusCode.BadRequest, "ErrorInvalidRecipients", "mail.recipient-unusable", true, true)]
    [InlineData(HttpStatusCode.BadRequest, "ErrorOther", "exchange.rejected", true, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, null, "exchange.rejected", true, false)]
    [InlineData(HttpStatusCode.BadGateway, null, "exchange.unavailable", false, false)]
    [InlineData(HttpStatusCode.InternalServerError, "ErrorInternalServerError", "exchange.unavailable", false, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, "exchange.throttled", false, false)]
    public async Task Answers_decide_whether_the_outbox_tries_again(HttpStatusCode status, string? code, string key, bool permanent, bool recipient)
    {
        graph.Answers.Enqueue(Answer(status, code));
        var (failure, message) = await FailAsync(Settings());
        Assert.Equal((key, permanent, recipient), (message.Key, failure.Permanent, failure.RecipientRejected));
        Assert.DoesNotContain("secret detail", failure.Message, StringComparison.Ordinal);
        Assert.Single(graph.Sent);
    }

    [Fact]
    public async Task A_refusal_is_checked_once_more_with_a_new_token()
    {
        var settings = Settings();
        await SendAsync(settings);
        graph.Answers.Enqueue(Answer(HttpStatusCode.Forbidden, "ErrorAccessDenied"));
        await SendAsync(settings);
        Assert.Equal(["token-1", "token-1", "token-2"], graph.Sent.Select(s => s.Token));

        graph.Answers.Enqueue(Answer(HttpStatusCode.Unauthorized));
        graph.Answers.Enqueue(Answer(HttpStatusCode.Forbidden, "ErrorAccessDenied"));
        var (failure, message) = await FailAsync(settings);
        Assert.Equal(("exchange.forbidden", true), (message.Key, failure.Permanent));
        Assert.Equal(5, graph.Sent.Count);
    }

    [Fact]
    public async Task Nothing_is_sent_while_Exchange_asks_to_wait()
    {
        var settings = Settings();
        graph.Answers.Enqueue(Answer(HttpStatusCode.TooManyRequests, "ApplicationThrottled", retryAfter: 120));
        Assert.False((await FailAsync(settings)).Failure.Permanent);
        clock.Now += TimeSpan.FromSeconds(119);
        Assert.Equal("exchange.throttled", (await FailAsync(settings)).Message.Key);
        Assert.Single(graph.Sent);
        clock.Now += TimeSpan.FromSeconds(2);
        await SendAsync(settings);
        Assert.Equal(2, graph.Sent.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "graph.auth-failed", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "graph.auth-throttled", false)]
    [InlineData(HttpStatusCode.BadGateway, "graph.failed", false)]
    public async Task A_sign_in_that_fails_for_now_is_tried_again(HttpStatusCode status, string key, bool permanent)
    {
        graph.Login = status;
        var (failure, message) = await FailAsync(Settings());
        Assert.Equal((key, permanent), (message.Key, failure.Permanent));
        Assert.Empty(graph.Sent);
    }

    [Fact]
    public async Task Lost_connections_and_timeouts_are_temporary()
    {
        graph.Answers.Enqueue(() => throw new HttpRequestException("reset"));
        graph.Answers.Enqueue(() => throw new TaskCanceledException("timeout"));
        var lost = await FailAsync(Settings());
        var late = await FailAsync(Settings());
        Assert.Equal(("graph.unreachable", false, "graph.timeout", false), (lost.Message.Key, lost.Failure.Permanent, late.Message.Key, late.Failure.Permanent));
    }

    [Fact]
    public async Task A_new_credential_gets_a_new_token_and_incomplete_settings_send_nothing()
    {
        await SendAsync(Settings());
        var changed = Settings();
        changed.ExchangeSecret = secrets.Protect("another");
        await SendAsync(changed);
        Assert.Contains("client_secret=another", graph.Logins[1], StringComparison.Ordinal);
        changed.ExchangeMailbox = null;
        Assert.Equal("exchange.not-configured", (await FailAsync(changed)).Message.Key);
        Assert.True((await FailAsync(Settings(), "not an address")).Failure.RecipientRejected);
        Assert.Equal(2, graph.Sent.Count);
    }

    [DatabaseFact]
    public async Task Saving_switches_the_way_of_sending_and_never_reuses_a_secret_elsewhere()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new AcreDb(new DbContextOptionsBuilder<AcreDb>().UseNpgsql(postgres.GetConnectionString()).Options);
        await db.Database.MigrateAsync();
        db.Settings.Add(new Settings { FallbackEmail = "fallback@example.test", BaseUrl = "https://acre.test", SmtpHost = "smtp.test", SmtpSender = "acre@example.test",
            SmtpUser = secrets.Protect("relay"), SmtpSecret = secrets.Protect("relay-password"), SmtpTestedAt = clock.Now });
        await db.SaveChangesAsync();
        var audit = new AuditLog(db, clock);
        var router = new MailRouter(new SmtpTransport(secrets, new Acre.Certificates.TrustStore()), transport);
        var settings = new SmtpSettings(db, new AlertService(db, clock), audit, secrets, router, new MailTemplates(new Text()), new Text(), clock);
        Task<Settings> Now() => db.Settings.AsNoTracking().SingleAsync();
        async Task Refused(string key, ExchangeInput input) =>
            Assert.Equal(key, (await Assert.ThrowsAsync<UserError>(() => settings.SaveExchangeAsync(input, "admin", default))).Text.Key);
        var input = new ExchangeInput(Tenant, Client, null, "client-secret", "acre@example.test");

        await Refused("err.source-tenant", input with { TenantId = "contoso" });
        await Refused("err.exchange-mailbox", input with { Mailbox = null });
        await Refused("err.exchange-secret", input with { Secret = null });
        await Refused("err.source-certificate", input with { CertificatePath = "graph.pfx" });
        Assert.Equal((MailRoute.Smtp, true), ((await Now()).MailRoute, (await Now()).SmtpTestedAt is not null));

        Assert.True(await settings.SaveExchangeAsync(input, "admin", default));
        var saved = await Now();
        Assert.Equal((MailRoute.ExchangeOnline, null, "smtp.test"), (saved.MailRoute, saved.SmtpTestedAt, saved.SmtpHost));
        Assert.DoesNotContain("client-secret", saved.ExchangeSecret, StringComparison.Ordinal);
        Assert.Equal(SmtpSettings.TestOutcome.Accepted, await settings.TestAsync("admin", default));
        Assert.Contains("fallback@example.test", Assert.Single(graph.Sent).Body, StringComparison.Ordinal);
        Assert.NotNull((await Now()).SmtpTestedAt);
        Assert.False(await settings.SaveExchangeAsync(input with { Secret = "" }, "admin", default));
        Assert.NotNull((await Now()).SmtpTestedAt);

        // The stored secret stays with its application.
        await Refused("err.exchange-secret", input with { Secret = null, ClientId = Guid.NewGuid().ToString() });
        Assert.True(await settings.SaveExchangeAsync(input with { Secret = null, CertificatePath = "/run/acre/secrets/graph-mail.pfx" }, "admin", default));
        Assert.Null((await Now()).ExchangeSecret);

        // Back to SMTP with the relay credentials that stayed stored; that needs a new test too.
        Assert.True(await settings.SaveAsync(new SmtpInput("smtp.test", 465, SmtpSecurity.Implicit, "acre@example.test", null, null, null, false), "admin", default));
        saved = await Now();
        Assert.Equal((MailRoute.Smtp, null, true), (saved.MailRoute, saved.SmtpTestedAt, saved.SmtpSecret is not null));
    }
}
