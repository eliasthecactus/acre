using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;

namespace Acre.Directory;

/// <summary>
/// Abacus through its user management REST API (/api/provisioning-users/v1), signed in as a service user with the
/// client credentials grant. Roles, user groups and the administrator classes become reviewable groups; users carry
/// their short name as sign-in name so they can be matched to directory accounts. Read-only: only GET requests.
/// </summary>
internal sealed class AbacusConnector(IHttpClientFactory clients, SecretBox secrets, TimeProvider clock, AppTokens tokens) : IDirectoryConnector
{
    private const string Api = "api/provisioning-users/v1/";
    internal const int PageSize = 100;

    /// <summary>The user classes reviewed as groups: who administers Abacus.</summary>
    internal static readonly (string Key, string Name)[] Classes =
    [
        ("mainAdministrator", "Abacus main administrators"),
        ("administrator", "Abacus administrators"),
        ("supervisor", "Abacus supervisors")
    ];

    public DirectoryKind Kind => DirectoryKind.Abacus;

    public async Task TestAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        tokens.Forget(source);
        var session = await ConnectAsync(client, source, ct);
        foreach (var path in new[] { "users", "roles", "groups" })
        {
            var (document, _) = await session.GetAsync($"{Api}{path}?page_size=1", ct);
            using (document)
                _ = Items(document!.RootElement).Count();
        }
    }

    public async Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = await ConnectAsync(client, source, ct);
        var inventory = new DirectoryInventory();

        await foreach (var role in ListAsync(session, "roles", "roleId", ct))
        {
            var id = RoleId(Guid(role, "roleId"));
            inventory.Observe(new(id, ObjectKind.Group, Name(role) ?? id, HasMetadata: true, Facet: Facets.Role,
                Detail: RoleScope(role)?.Encode()));
            inventory.Groups.TryAdd(id, new());
        }
        await foreach (var group in ListAsync(session, "groups", "groupId", ct))
        {
            var id = GroupId(Guid(group, "groupId"));
            inventory.Observe(new(id, ObjectKind.Group, Name(group) ?? id, HasMetadata: true, Facet: Facets.Group,
                Enabled: AppApi.Bool(group, "inactive") is { } inactive ? !inactive : null));
            var membership = new GroupMembership();
            inventory.Groups[id] = membership;
            foreach (var user in Guids(group, "userIds"))
            {
                membership.Members.Add(user);
                inventory.Observe(new(user, ObjectKind.User, null));
            }
            foreach (var nested in Guids(group, "groupIds"))
            {
                membership.Members.Add(GroupId(nested));
                inventory.Observe(new(GroupId(nested), ObjectKind.Group, null));
            }
        }
        foreach (var (key, name) in Classes)
        {
            inventory.Observe(new(ClassId(key), ObjectKind.Group, name, HasMetadata: true, Facet: Facets.Class,
                Detail: new Msg($"abacus.class.{key}").Encode()));
            inventory.Groups[ClassId(key)] = new();
        }
        await foreach (var user in ListAsync(session, "users", "userId", ct))
        {
            var id = Guid(user, "userId");
            var login = AppApi.Text(AppApi.String(user, "name"), 256);
            var disabled = user.TryGetProperty("userLogin", out var account) ? AppApi.Bool(account, "accountDisabled") : null;
            inventory.Observe(new(id, ObjectKind.User, AppApi.Text(AppApi.String(user, "fullName")) ?? login ?? id,
                DirectoryAddress.Parse(AppApi.String(user, "mailAddress")), disabled is { } off ? !off : null, HasMetadata: true,
                Language: AppApi.String(user, "language"), Login: login));
            foreach (var role in Guids(user, "roles"))
            {
                // A role the role list did not return is not shown as a group of its own; its members still are known.
                if (inventory.Groups.TryGetValue(RoleId(role), out var membership))
                    membership.Members.Add(id);
            }
            if (user.TryGetProperty("userClass", out var classes))
                foreach (var (key, _) in Classes)
                    if (AppApi.Bool(classes, key) == true)
                        inventory.Groups[ClassId(key)].Members.Add(id);
        }
        inventory.EnumeratedKinds.UnionWith([ObjectKind.Group, ObjectKind.User]);
        return inventory;
    }

    public async Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
    {
        if (!System.Guid.TryParseExact(externalId, "D", out var id)) return new(OwnerStatus.Unverified);
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = await ConnectAsync(client, source, ct);
        var (document, _) = await session.GetAsync($"{Api}users/{id:D}", ct, allowMissing: true);
        using (document)
        {
            if (document is null) return new(OwnerStatus.Missing);
            var user = document.RootElement;
            var disabled = user.TryGetProperty("userLogin", out var account) ? AppApi.Bool(account, "accountDisabled") : null;
            return DirectoryAddress.Owner(disabled is { } off ? !off : null, AppApi.String(user, "mailAddress"));
        }
    }

    internal static string RoleId(string id) => $"role:{id}";
    internal static string GroupId(string id) => $"group:{id}";
    internal static string ClassId(string key) => $"class:{key}";

    private async Task<AppSession> ConnectAsync(HttpClient client, DirectorySource source, CancellationToken ct)
    {
        var root = AppApi.BaseUri(source);
        if (string.IsNullOrWhiteSpace(source.ClientId))
            throw new DirectoryFailure("abacus.client-missing");
        await tokens.GetAsync(source, false, token => RequestTokenAsync(client, source, root, token), ct);
        return new AppSession(client, root, (renew, token) => tokens.GetAsync(source, renew, t => RequestTokenAsync(client, source, root, t), token), clock);
    }

    /// <summary>Finds the token endpoint through OpenID discovery on the same host and signs in with client credentials.</summary>
    private async Task<(string, TimeSpan)> RequestTokenAsync(HttpClient client, DirectorySource source, Uri root, CancellationToken ct)
    {
        var secret = AppApi.OpenSecret(secrets, source.Secret) ?? throw new DirectoryFailure("app.no-credential");
        Uri endpoint;
        using (var discovery = new HttpRequestMessage(HttpMethod.Get, new Uri(root, ".well-known/openid-configuration")))
        using (var response = await AppApi.SendAsync(client, discovery, ct))
        {
            if (!response.IsSuccessStatusCode)
                throw new DirectoryFailure("abacus.discovery-failed", (int)response.StatusCode);
            using var document = await AppApi.ReadJsonAsync(response, ct);
            // The client secret only ever goes to the configured host.
            if (!Uri.TryCreate(AppApi.String(document.RootElement, "token_endpoint"), UriKind.Absolute, out endpoint!) ||
                endpoint.Scheme != Uri.UriSchemeHttps || !string.Equals(endpoint.Host, root.Host, StringComparison.OrdinalIgnoreCase) ||
                endpoint.Port != root.Port)
                throw new DirectoryFailure("abacus.token-endpoint");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" })
        };
        // RFC 6749, 2.3.1: both values are form-encoded before they are joined.
        var credentials = $"{Uri.EscapeDataString(source.ClientId!.Trim())}:{Uri.EscapeDataString(secret)}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        using var tokenResponse = await AppApi.SendAsync(client, request, ct);
        if (!tokenResponse.IsSuccessStatusCode)
            throw new DirectoryFailure(tokenResponse.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                ? "app.auth-failed" : "app.failed", (int)tokenResponse.StatusCode);
        using var tokenDocument = await AppApi.ReadJsonAsync(tokenResponse, ct);
        var token = AppApi.String(tokenDocument.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new DirectoryFailure("app.no-token");
        return (token, AppTokens.Lifetime(tokenDocument.RootElement));
    }

    /// <summary>
    /// Pages through a collection with page_size and last_key. The next key comes from the Last-Key response header,
    /// a lastKey property, or else the ID of the page's last entry; a short page ends the list.
    /// </summary>
    internal static async IAsyncEnumerable<JsonElement> ListAsync(AppSession session, string collection, string idField,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? key = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var path = $"{Api}{collection}?page_size={PageSize}" + (key is null ? "" : $"&last_key={Uri.EscapeDataString(key)}");
            var (document, headers) = await session.GetAsync(path, ct);
            using (document)
            {
                var root = document!.RootElement;
                var count = 0;
                string? lastId = null;
                foreach (var item in Items(root))
                {
                    count++;
                    lastId = AppApi.String(item, idField);
                    yield return item.Clone();
                }
                if (count < PageSize)
                    yield break;
                var next = (headers is not null && headers.TryGetValues("Last-Key", out var values) ? values.FirstOrDefault() : null)
                    ?? AppApi.String(root, "lastKey") ?? AppApi.String(root, "last_key") ?? lastId;
                if (string.IsNullOrEmpty(next) || !seen.Add(next))
                    throw new DirectoryFailure("abacus.paging");
                key = next;
            }
        }
    }

    /// <summary>The entries of a list response: a JSON array, or an object holding one.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray();
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var name in new[] { "value", "items", "data", "content", "records" })
                if (root.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array)
                    return items.EnumerateArray();
        throw new DirectoryFailure("app.invalid-response");
    }

    private static string Guid(JsonElement value, string name) =>
        System.Guid.TryParse(AppApi.String(value, name), out var id) && id != System.Guid.Empty ? id.ToString("D")
            : throw new DirectoryFailure("abacus.invalid-id");

    private static IEnumerable<string> Guids(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in items.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && System.Guid.TryParse(item.GetString(), out var id) && id != System.Guid.Empty)
                yield return id.ToString("D");
    }

    /// <summary>A multilingual name ({"data": {"de": …, "en": …}}): German, then English, then any.</summary>
    internal static string? Name(JsonElement value)
    {
        if (!value.TryGetProperty("name", out var name)) return null;
        if (name.ValueKind == JsonValueKind.String) return AppApi.Text(name.GetString());
        if (name.ValueKind != JsonValueKind.Object || !name.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        string? first = null;
        foreach (var language in new[] { "de", "DE", "en", "EN" })
            if (AppApi.Text(AppApi.String(data, language)) is { } text) return text;
        foreach (var entry in data.EnumerateObject())
            if (entry.Value.ValueKind == JsonValueKind.String && AppApi.Text(entry.Value.GetString()) is { } text) { first = text; break; }
        return first;
    }

    /// <summary>The menu set and mandants a role covers.</summary>
    internal static Msg? RoleScope(JsonElement role)
    {
        var menu = AppApi.Text(AppApi.String(role, "menuSet"), 80);
        if (!role.TryGetProperty("mandantSet", out var set) || set.ValueKind != JsonValueKind.Object)
            return menu is null ? null : new Msg("abacus.role-menu", menu);
        var number = AppApi.Number(set, "mandantNumber");
        var mandants = AppApi.Text(AppApi.String(set, "mandantRange"), 200) ??
            (number > 0 ? number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
        if (AppApi.Bool(set, "allMandants") == true)
            return menu is null ? new Msg("abacus.role-all") : new Msg("abacus.role-menu-all", menu);
        if (mandants is null)
            return menu is null ? null : new Msg("abacus.role-menu", menu);
        return menu is null ? new Msg("abacus.role-mandants", mandants) : new Msg("abacus.role-menu-mandants", menu, mandants);
    }
}
