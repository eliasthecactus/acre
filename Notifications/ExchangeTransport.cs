using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;

namespace Acre.Notifications;

/// <summary>Hands each mail to the way of sending chosen in the settings.</summary>
public sealed class MailRouter(SmtpTransport smtp, ExchangeTransport exchange) : IMailTransport
{
    public Task SendAsync(Settings settings, string recipient, MailMessageText message, CancellationToken ct) =>
        settings.MailRoute == MailRoute.ExchangeOnline ? exchange.SendAsync(settings, recipient, message, ct) : smtp.SendAsync(settings, recipient, message, ct);
}

/// <summary>
/// Sends through Exchange Online with Microsoft Graph, as one mailbox and with an app registration of its own. One attempt
/// per call: the outbox owns the retries. A singleton, because it keeps the access token and Microsoft's requests to wait.
/// </summary>
public sealed partial class ExchangeTransport : IMailTransport
{
    private readonly IHttpClientFactory clients;
    private readonly EntraConnector entra;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private (Identity Identity, string Token, DateTimeOffset ExpiresAt)? cached;
    private (Identity Identity, string Mailbox, DateTimeOffset Until)? pause;

    internal ExchangeTransport(IHttpClientFactory clients, EntraConnector entra, TimeProvider clock) =>
        (this.clients, this.entra, this.clock) = (clients, entra, clock);

    /// <summary>The application and credential a token belongs to; the secret as it is stored, encrypted.</summary>
    private sealed record Identity(string? Tenant, string? Client, string? CertificatePath, string? Secret);

    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(10);

    public async Task SendAsync(Settings settings, string recipient, MailMessageText text, CancellationToken ct)
    {
        if (!settings.MailConfigured || !Input.TryMailbox(settings.ExchangeMailbox, out var mailbox))
            throw new MailFailure(new Msg("exchange.not-configured"), true);
        if (!Input.TryMailbox(recipient, out var destination))
            throw new MailFailure(new Msg("mail.recipient-unusable"), true, true);
        var identity = new Identity(settings.ExchangeTenantId, settings.ExchangeClientId, settings.ExchangeCertificatePath, settings.ExchangeSecret);
        lock (gate)
            if (pause is { } wait && wait.Identity == identity && wait.Mailbox == mailbox.Address && wait.Until > clock.GetUtcNow())
                throw new MailFailure(new Msg("exchange.throttled"), false);

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var body = Compose(destination.Address, text);
            using var client = clients.CreateClient(EntraConnector.HttpClientName);
            var (token, fresh) = await TokenAsync(identity, timer.Token);
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailbox.Address)}/sendMail");
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request, timer.Token);
                // Accepted is not delivered: Exchange reports an unknown address later, to the sending mailbox.
                if (response.IsSuccessStatusCode)
                    return;
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // The token may be older than a permission granted meanwhile.
                    lock (gate) cached = null;
                    if (!fresh)
                    {
                        (token, fresh) = await TokenAsync(identity, timer.Token);
                        continue;
                    }
                }
                throw Failure(response, await CodeAsync(response, timer.Token), identity, mailbox.Address);
            }
        }
        catch (DirectoryFailure error)
        {
            var problem = Msg.TryDecode(error.Message, out var message) ? message! : new Msg("graph.failed");
            throw new MailFailure(problem, problem.Key is not ("graph.timeout" or "graph.unreachable" or "graph.auth-throttled" or "graph.failed"
                or "graph.invalid-response"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MailFailure(new Msg("graph.timeout"), false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new MailFailure(new Msg("graph.unreachable"), false);
        }
    }

    private async Task<(string Token, bool Fresh)> TokenAsync(Identity identity, CancellationToken ct)
    {
        lock (gate)
            if (cached is { } known && known.Identity == identity && known.ExpiresAt - clock.GetUtcNow() > TimeSpan.FromMinutes(5))
                return (known.Token, false);
        var (token, lifetime) = await entra.AppTokenAsync(new DirectorySource
        {
            Kind = DirectoryKind.Entra, TenantId = identity.Tenant, ClientId = identity.Client,
            CertificatePath = identity.CertificatePath, Secret = identity.Secret
        }, ct);
        lock (gate)
            cached = (identity, token, clock.GetUtcNow() + lifetime);
        return (token, true);
    }

    private MailFailure Failure(HttpResponseMessage response, string? code, Identity identity, string mailbox)
    {
        var status = (int)response.StatusCode;
        var reason = code ?? status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (response.StatusCode)
        {
            case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable:
                var now = clock.GetUtcNow();
                var wait = response.Headers.RetryAfter is { } retry ? retry.Delta ?? retry.Date - now ?? TimeSpan.Zero : TimeSpan.FromSeconds(30);
                lock (gate)
                    pause = (identity, mailbox, now + (wait < MaxPause ? wait : MaxPause));
                return new MailFailure(new Msg("exchange.throttled"), false);
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                return new MailFailure(new Msg("exchange.forbidden", mailbox, reason), true);
            case HttpStatusCode.NotFound:
                return new MailFailure(new Msg("exchange.mailbox-missing", mailbox, reason), true);
            case HttpStatusCode.BadRequest when code == "ErrorInvalidRecipients":
                return new MailFailure(new Msg("mail.recipient-unusable"), true, true);
            case HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict:
            case >= HttpStatusCode.InternalServerError:
                return new MailFailure(new Msg("exchange.unavailable", reason), false);
            default:
                return new MailFailure(new Msg("exchange.rejected", reason), true);
        }
    }

    /// <summary>
    /// The message as JSON. MIME would carry the plain text too, but only JSON can keep the mail out of Sent Items, where
    /// everyone with access to the mailbox could open the personal review links.
    /// </summary>
    internal static string Compose(string recipient, MailMessageText text)
    {
        var images = text.Html is null ? [] : new[] { text.Logo, text.DarkLogo }.OfType<MailImage>();
        return JsonSerializer.Serialize(new
        {
            message = new
            {
                subject = text.Subject,
                body = new { contentType = text.Html is null ? "Text" : "HTML", content = text.Html ?? text.Body },
                toRecipients = new[] { new { emailAddress = new { address = recipient } } },
                attachments = images.Select(image => new Dictionary<string, object>
                {
                    ["@odata.type"] = "#microsoft.graph.fileAttachment",
                    ["name"] = image.ContentId + SmtpTransport.Extension(image.ContentType),
                    ["contentType"] = image.ContentType,
                    ["contentId"] = image.ContentId,
                    ["isInline"] = true,
                    ["contentBytes"] = Convert.ToBase64String(image.Data)
                }).ToArray()
            },
            saveToSentItems = false
        });
    }

    /// <summary>Graph's machine-readable error code, or null. Only a plain word is taken, since it is stored and shown.</summary>
    private static async Task<string?> CodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() is { } value && Word().IsMatch(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.]{1,80}\z")]
    private static partial Regex Word();
}
