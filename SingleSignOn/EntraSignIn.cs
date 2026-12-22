using Acre.Data;
using Acre.Directory;
using Microsoft.AspNetCore.WebUtilities;

namespace Acre.SingleSignOn;

/// <summary>
/// Sign-in with Microsoft Entra: OpenID Connect with an authorization code and PKCE, using the app registration and credential
/// of the directory source. Who the person is comes from the ID token; what they may do is asked live from Microsoft Graph.
/// </summary>
internal sealed class EntraSignIn(EntraConnector entra, IdentityTokens tokens)
{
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
        if (await tokens.ValidateAsync(token, $"https://login.microsoftonline.com/{tenant:D}/v2.0", application.ToString("D"), EntraConnector.HttpClientName, "graph.unreachable", ct) is not { } claims ||
            AppApi.String(claims, "nonce") != ticket.Nonce || AppApi.String(claims, "tid") != tenant.ToString("D") ||
            !Guid.TryParseExact(AppApi.String(claims, "oid"), "D", out var subject) || subject == Guid.Empty)
            throw new DirectoryFailure("sso.token-invalid");
        return subject.ToString("D");
    }

    public Task<AccountAccess> CheckAsync(DirectorySource source, string subject, IReadOnlyCollection<string> groups, CancellationToken ct) =>
        entra.CheckAccessAsync(source, subject, groups, ct);

    private static (Guid Tenant, Guid Application) Ids(DirectorySource source) =>
        Guid.TryParse(source.TenantId, out var tenant) && tenant != Guid.Empty && Guid.TryParse(source.ClientId, out var application) && application != Guid.Empty
            ? (tenant, application) : throw new DirectoryFailure("graph.ids-missing");
}
