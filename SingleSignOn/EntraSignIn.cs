using System.Collections.Concurrent;
using System.Security.Claims;
using Acre.Data;
using Acre.Directory;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Acre.SingleSignOn;

/// <summary>
/// Sign-in with Microsoft Entra: OpenID Connect with an authorization code and PKCE, using the app registration and credential
/// of the directory source. Who the person is comes from the ID token; what they may do is asked live from Microsoft Graph.
/// </summary>
internal sealed class EntraSignIn(EntraConnector entra, IHttpClientFactory clients, TimeProvider time)
{
    private readonly ConcurrentDictionary<Guid, ConfigurationManager<OpenIdConnectConfiguration>> metadata = new();

    /// <summary>The address at Microsoft that starts a sign-in.</summary>
    public static string AuthorizeUrl(DirectorySource source, SignInTicket ticket, string redirectUri, string? hint)
    {
        var (tenant, application) = Ids(source);
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = application.ToString("D"), ["response_type"] = "code", ["response_mode"] = "query",
            ["redirect_uri"] = redirectUri, ["scope"] = "openid profile email", ["state"] = ticket.State, ["nonce"] = ticket.Nonce,
            ["code_challenge"] = ticket.Challenge, ["code_challenge_method"] = "S256"
        };
        // With an address the right account is clear; without one, a shared browser must not pick the last person silently.
        if (hint is null) query["prompt"] = "select_account";
        else query["login_hint"] = hint;
        return QueryHelpers.AddQueryString($"https://login.microsoftonline.com/{tenant:D}/oauth2/v2.0/authorize", query);
    }

    /// <summary>The object ID of the person who signed in, after every check of the ID token passed.</summary>
    public async Task<string> RedeemAsync(DirectorySource source, SignInTicket ticket, string code, string redirectUri, CancellationToken ct)
    {
        var (tenant, application) = Ids(source);
        var token = await entra.RedeemAsync(source, code, ticket.Verifier, redirectUri, ct);
        var manager = metadata.GetOrAdd(tenant, id => new ConfigurationManager<OpenIdConnectConfiguration>(
            $"https://login.microsoftonline.com/{id:D}/v2.0/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), new Documents(clients)));
        var identity = await ValidateAsync(token, manager, tenant, application, ct);
        if (identity is null)
        {
            // Microsoft may have changed its signing keys since they were read.
            manager.RequestRefresh();
            identity = await ValidateAsync(token, manager, tenant, application, ct);
        }
        if (identity is null || identity.FindFirst("nonce")?.Value != ticket.Nonce || identity.FindFirst("tid")?.Value != tenant.ToString("D") ||
            !Guid.TryParseExact(identity.FindFirst("oid")?.Value, "D", out var subject) || subject == Guid.Empty)
            throw new DirectoryFailure("sso.token-invalid");
        return subject.ToString("D");
    }

    public Task<AccountAccess> CheckAsync(DirectorySource source, string subject, IReadOnlyCollection<string> groups, CancellationToken ct) =>
        entra.CheckAccessAsync(source, subject, groups, ct);

    private async Task<ClaimsIdentity?> ValidateAsync(string token, ConfigurationManager<OpenIdConnectConfiguration> manager, Guid tenant, Guid application, CancellationToken ct)
    {
        OpenIdConnectConfiguration configuration;
        try { configuration = await manager.GetConfigurationAsync(ct); }
        catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException)
        { throw new DirectoryFailure("graph.unreachable"); }
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = $"https://login.microsoftonline.com/{tenant:D}/v2.0", ValidAudience = application.ToString("D"),
            IssuerSigningKeys = configuration.SigningKeys, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireSignedTokens = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromMinutes(5),
            LifetimeValidator = (from, until, _, p) => until is { } end && end + p.ClockSkew > time.GetUtcNow().UtcDateTime &&
                (from is null || from - p.ClockSkew <= time.GetUtcNow().UtcDateTime)
        });
        return result.IsValid ? result.ClaimsIdentity : null;
    }

    private static (Guid Tenant, Guid Application) Ids(DirectorySource source) =>
        Guid.TryParse(source.TenantId, out var tenant) && tenant != Guid.Empty && Guid.TryParse(source.ClientId, out var application) && application != Guid.Empty
            ? (tenant, application) : throw new DirectoryFailure("graph.ids-missing");

    /// <summary>Reads the provider's metadata with the same client as Graph, so uploaded authorities count here too.</summary>
    private sealed class Documents(IHttpClientFactory clients) : IDocumentRetriever
    {
        public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            if (!address.StartsWith("https://login.microsoftonline.com/", StringComparison.Ordinal))
                throw new IOException("Unexpected metadata address.");
            using var client = clients.CreateClient(EntraConnector.HttpClientName);
            return await client.GetStringAsync(address, cancel);
        }
    }
}
