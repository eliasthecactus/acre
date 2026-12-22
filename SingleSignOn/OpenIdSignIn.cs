using System.Net.Http.Headers;
using System.Text.Json;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Acre.SingleSignOn;

/// <param name="RefreshToken">For the next check; null when the provider gave none.</param>
internal sealed record OpenIdAnswer(string Subject, AccountAccess Access, string? RefreshToken);

/// <summary>
/// Sign-in with Keycloak and authentik: OpenID Connect with an authorization code and PKCE. The groups come by name from a
/// claim, and are read again by renewing the tokens.
/// </summary>
internal sealed class OpenIdSignIn(IdentityTokens tokens, IHttpClientFactory clients, SecretBox secrets)
{
    private const string Unreachable = "app.unreachable";
    public const string DefaultGroupsClaim = "groups";

    /// <summary>Whether the address answers and is the issuer it says it is. Does not try the client and its secret.</summary>
    public Task TestAsync(SignInProvider provider, CancellationToken ct) => ReadAsync(provider, ct);

    public async Task<string> AuthorizeUrlAsync(SignInProvider provider, SignInTicket ticket, string redirectUri, string? hint, CancellationToken ct)
    {
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId, ["response_type"] = "code", ["redirect_uri"] = redirectUri, ["scope"] = Scope(provider),
            ["state"] = ticket.State, ["nonce"] = ticket.Nonce, ["code_challenge"] = ticket.Challenge, ["code_challenge_method"] = "S256"
        };
        if (hint is not null) query["login_hint"] = hint;
        return QueryHelpers.AddQueryString((await ReadAsync(provider, ct)).AuthorizationEndpoint, query);
    }

    public async Task<OpenIdAnswer> RedeemAsync(SignInProvider provider, SignInTicket ticket, string code, string redirectUri,
        IReadOnlyCollection<string> groups, CancellationToken ct)
    {
        using var answer = await RequestAsync(provider, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["code_verifier"] = ticket.Verifier
        }, ct) ?? throw new DirectoryFailure("sso.code-rejected");
        if (AppApi.String(answer.RootElement, "id_token") is not { } token)
            throw new DirectoryFailure("sso.token-invalid");
        var claims = await ValidateAsync(provider, token, ct);
        if (AppApi.String(claims, "nonce") != ticket.Nonce)
            throw new DirectoryFailure("sso.token-invalid");
        return await AnswerAsync(provider, answer.RootElement, claims, Subject(claims), null, groups, ct);
    }

    /// <summary>
    /// Asks again with the refresh token. The answer is without access when the provider no longer accepts it: the account was
    /// disabled, or the session there ended.
    /// </summary>
    public async Task<OpenIdAnswer> RenewAsync(SignInProvider provider, string subject, string refreshToken, IReadOnlyCollection<string> groups, CancellationToken ct)
    {
        var current = AppApi.OpenSecret(secrets, refreshToken) ?? throw new DirectoryFailure("app.secret-unreadable");
        using var answer = await RequestAsync(provider, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = current }, ct);
        if (answer is null)
            return new OpenIdAnswer(subject, AccountAccess.None, null);
        // A provider may leave the ID token out when renewing; the user info then says the same.
        JsonElement? claims = AppApi.String(answer.RootElement, "id_token") is { } token ? await ValidateAsync(provider, token, ct) : null;
        if (claims is { } known && Subject(known) != subject)
            throw new DirectoryFailure("sso.token-invalid");
        return await AnswerAsync(provider, answer.RootElement, claims, subject, current, groups, ct);
    }

    private async Task<OpenIdAnswer> AnswerAsync(SignInProvider provider, JsonElement answer, JsonElement? claims, string subject, string? current,
        IReadOnlyCollection<string> groups, CancellationToken ct)
    {
        var name = provider.GroupsClaim ?? DefaultGroupsClaim;
        var memberOf = claims is { } token ? Values(token, name) : null;
        JsonElement? info = null;
        // Providers can be set to keep claims out of the ID token.
        if (memberOf is null || claims is not { } known || Address(known) is null)
        {
            info = await UserInfoAsync(provider, answer, subject, ct);
            memberOf ??= info is { } more ? Values(more, name) : null;
        }
        string? Find(Func<JsonElement, string?> read) => (claims is { } c ? read(c) : null) ?? (info is { } i ? read(i) : null);
        var access = new AccountAccess(true, AppApi.Text(Find(c => AppApi.String(c, "name")), 256), AppApi.Text(Find(Address), 320),
            groups.Where((memberOf ?? []).Contains).ToArray());
        var refresh = AppApi.String(answer, "refresh_token") ?? current;
        return new OpenIdAnswer(subject, access, refresh is null ? null : secrets.Protect(refresh));
    }

    private async Task<JsonElement?> UserInfoAsync(SignInProvider provider, JsonElement answer, string subject, CancellationToken ct)
    {
        if ((await ReadAsync(provider, ct)).UserInfoEndpoint is not { Length: > 0 } address || AppApi.String(answer, "access_token") is not { } token)
            return null;
        using var client = clients.CreateClient(AppApi.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, Https(address));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await AppApi.SendAsync(client, request, ct);
        if (!response.IsSuccessStatusCode)
            throw AppApi.StatusFailure(response.StatusCode);
        using var document = await AppApi.ReadJsonAsync(response, ct);
        // Required by the specification: user info of someone else must not count.
        return AppApi.String(document.RootElement, "sub") == subject ? document.RootElement.Clone() : throw new DirectoryFailure("sso.token-invalid");
    }

    /// <summary>The answer of the token endpoint, or null when it did not accept the code or refresh token.</summary>
    private async Task<JsonDocument?> RequestAsync(SignInProvider provider, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = provider.ClientId ?? "";
        fields["client_secret"] = AppApi.OpenSecret(secrets, provider.Secret) ?? throw new DirectoryFailure("app.no-credential");
        using var client = clients.CreateClient(AppApi.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, Https((await ReadAsync(provider, ct)).TokenEndpoint)) { Content = new FormUrlEncodedContent(fields) };
        using var response = await AppApi.SendAsync(client, request, ct);
        if (response.IsSuccessStatusCode)
            return await AppApi.ReadJsonAsync(response, ct);
        if ((int)response.StatusCode is < 400 or >= 500 || response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw AppApi.StatusFailure(response.StatusCode);
        using var error = await AppApi.ReadJsonAsync(response, ct);
        return AppApi.String(error.RootElement, "error") == "invalid_grant" ? null : throw new DirectoryFailure("sso.client-rejected");
    }

    private async Task<JsonElement> ValidateAsync(SignInProvider provider, string token, CancellationToken ct)
    {
        var claims = await tokens.ValidateAsync(token, provider.Authority!, provider.ClientId!, AppApi.HttpClientName, Unreachable, ct);
        // Issued to another client that merely names this one as an audience.
        return claims is { } valid && AppApi.String(valid, "azp") is var party && (party is null || party == provider.ClientId)
            ? valid : throw new DirectoryFailure("sso.token-invalid");
    }

    private async Task<OpenIdConnectConfiguration> ReadAsync(SignInProvider provider, CancellationToken ct)
    {
        var configuration = await tokens.ReadAsync(provider.Authority!, AppApi.HttpClientName, Unreachable, ct);
        if (configuration.Issuer?.TrimEnd('/') != provider.Authority)
            throw new DirectoryFailure("sso.issuer-differs");
        Https(configuration.AuthorizationEndpoint);
        Https(configuration.TokenEndpoint);
        return configuration;
    }

    private static Uri Https(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        ? uri : throw new DirectoryFailure("app.invalid-response");

    // authentik gives a refresh token only for offline_access. Keycloak always does, and would start a session of weeks for it.
    private static string Scope(SignInProvider provider) => provider.Kind == SignInKind.Authentik ? "openid profile email offline_access" : "openid profile email";

    private static string Subject(JsonElement claims) => AppApi.String(claims, "sub") is { Length: > 0 and <= 255 } subject ? subject : throw new DirectoryFailure("sso.token-invalid");
    private static string? Address(JsonElement claims) => AppApi.String(claims, "email") ?? AppApi.String(claims, "preferred_username");

    /// <summary>The values of a claim; null when it is not there, which is not the same as an empty list.</summary>
    private static HashSet<string>? Values(JsonElement claims, string name) => !claims.TryGetProperty(name, out var value) ? null : value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal),
        _ => null
    };
}
