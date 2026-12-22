using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Acre.Directory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Acre.SingleSignOn;

/// <summary>Reads and caches the metadata of OpenID Connect providers and checks their ID tokens.</summary>
internal sealed class IdentityTokens(IHttpClientFactory clients, TimeProvider time)
{
    // Only signatures of the provider's private key. One made with the shared client secret (HS256) would prove nothing here.
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512
    ];

    private readonly ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> metadata = new();

    /// <param name="authority">The issuer address without a trailing slash.</param>
    /// <param name="client">The name of the HTTP client to read with.</param>
    /// <param name="unreachable">What to report when the metadata cannot be read.</param>
    public async Task<OpenIdConnectConfiguration> ReadAsync(string authority, string client, string unreachable, CancellationToken ct)
    {
        try { return await Manager(authority, client).GetConfigurationAsync(ct); }
        catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new DirectoryFailure(unreachable); }
    }

    /// <summary>What the token says, once its signature, issuer, audience and lifetime are right; null otherwise.</summary>
    public async Task<JsonElement?> ValidateAsync(string token, string authority, string audience, string client, string unreachable, CancellationToken ct)
    {
        if (await CheckAsync(token, await ReadAsync(authority, client, unreachable, ct), authority, audience) is { } claims)
            return claims;
        // The provider may have changed its signing keys since they were read.
        Manager(authority, client).RequestRefresh();
        return await CheckAsync(token, await ReadAsync(authority, client, unreachable, ct), authority, audience);
    }

    private async Task<JsonElement?> CheckAsync(string token, OpenIdConnectConfiguration configuration, string authority, string audience)
    {
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            // authentik's issuer ends with a slash, the others' do not.
            ValidIssuers = [authority, authority + "/"], ValidAudience = audience,
            IssuerSigningKeys = configuration.SigningKeys, ValidAlgorithms = Algorithms,
            RequireSignedTokens = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromMinutes(5),
            LifetimeValidator = (from, until, _, p) => until is { } end && end + p.ClockSkew > time.GetUtcNow().UtcDateTime &&
                (from is null || from - p.ClockSkew <= time.GetUtcNow().UtcDateTime)
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken valid)
            return null;
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(valid.EncodedPayload));
        return payload.RootElement.Clone();
    }

    private ConfigurationManager<OpenIdConnectConfiguration> Manager(string authority, string client) =>
        metadata.GetOrAdd(authority, address => new ConfigurationManager<OpenIdConnectConfiguration>(
            address + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), new Documents(clients, client)));

    /// <summary>Reads with the client of the connectors, so uploaded authorities count here too.</summary>
    private sealed class Documents(IHttpClientFactory clients, string name) : IDocumentRetriever
    {
        public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The provider's metadata names an address without HTTPS.");
            using var client = clients.CreateClient(name);
            return await client.GetStringAsync(address, cancel);
        }
    }
}
