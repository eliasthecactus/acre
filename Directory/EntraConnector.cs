using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;

namespace Acre.Directory;

internal sealed class EntraConnector(IHttpClientFactory clients, SecretBox secrets, TimeProvider clock, GraphThrottle throttle)
    : IDirectoryConnector
{
    internal const string HttpClientName = "Acre.Directory.Graph";
    private const string Groups = "groups?$select=id,displayName,visibility,onPremisesSyncEnabled,onPremisesSecurityIdentifier";
    private const string Users = "users?$select=id,displayName,givenName,surname,accountEnabled,mail,preferredLanguage,userPrincipalName,createdDateTime,onPremisesSyncEnabled,onPremisesSecurityIdentifier";
    private const string SignIns = "users?$select=id,signInActivity";
    private const string Principals = "servicePrincipals?$select=id,displayName,accountEnabled";
    // Graph returns 100 objects per page by default; 999 is the documented maximum for these collections.
    private const string FullPage = "&$top=999";
    // With sign-in activity, Graph returns at most 500 users per page.
    private const string SignInPage = "&$top=500";
    private readonly ConcurrentDictionary<(long Source, long Revision), CachedToken> tokens = new();
    private const string GraphHost = "graph.microsoft.com";
    private static readonly Uri GraphRoot = new($"https://{GraphHost}/v1.0/");
    private const int ReadConcurrency = 8;

    public DirectoryKind Kind => DirectoryKind.Entra;

    public async Task TestAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(HttpClientName);
        var session = await ConnectAsync(client, source, fresh: true, ct);
        var user = await FirstIdAsync(session, Users + "&$top=1", ct);
        if (user is not null)
        {
            using var details = await session.ReadAsync($"users/{user}?$select=id,accountEnabled,mail", ct);
            if (details is null || Id(details.RootElement) != user || Enabled(details.RootElement) is null)
                throw new DirectoryFailure("graph.status-missing");
        }
        if (source.ReadSignIns)
        {
            try { using var signIns = await session.ReadAsync(SignIns + "&$top=1", ct); }
            catch (DirectoryFailure error) { throw new DirectoryFailure(SignInFailure(error)); }
        }
        using (var sample = await session.ReadAsync(Groups + "&$top=50", ct))
        {
            string? first = null;
            string? hidden = null;
            foreach (var group in Items(sample))
            {
                var id = Id(group);
                first ??= id;
                if (StringProperty(group, "visibility") == "HiddenMembership") hidden ??= id;
            }
            if (first is not null) await FirstIdAsync(session, $"groups/{first}/members?$top=1", ct);
            if (hidden is not null && hidden != first) await FirstIdAsync(session, $"groups/{hidden}/members?$top=1", ct);
        }
        var principal = await FirstIdAsync(session, Principals + "&$top=1", ct);
        if (principal is not null) await FirstIdAsync(session, $"servicePrincipals/{principal}/memberOf?$top=1", ct);
    }

    public async Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(HttpClientName);
        var session = await ConnectAsync(client, source, fresh: false, ct);
        var inventory = new DirectoryInventory();
        var groups = new Dictionary<string, bool>(StringComparer.Ordinal);
        await foreach (var value in session.ListAsync(Groups + FullPage, ct))
        {
            var id = Id(value);
            inventory.Observe(new(id, ObjectKind.Group, StringProperty(value, "displayName"), HasMetadata: true,
                Sid: SyncedSid(value)));
            if (groups.TryAdd(id, StringProperty(value, "visibility") == "HiddenMembership"))
                inventory.Groups.Add(id, new());
        }
        await foreach (var value in session.ListAsync(Users + FullPage, ct))
        {
            inventory.Observe(new(Id(value), ObjectKind.User, StringProperty(value, "displayName"),
                DirectoryAddress.Parse(StringProperty(value, "mail")), Enabled(value), HasMetadata: true,
                Language: StringProperty(value, "preferredLanguage"), Login: StringProperty(value, "userPrincipalName"),
                GivenName: StringProperty(value, "givenName"), Surname: StringProperty(value, "surname"),
                Sid: SyncedSid(value), CreatedAt: TimeProperty(value, "createdDateTime")));
        }
        inventory.EnumeratedKinds.UnionWith([ObjectKind.Group, ObjectKind.User]);
        if (source.ReadSignIns)
            await ReadSignInsAsync(session, inventory, ct);

        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = ReadConcurrency };
        // Every direct read owns one group accumulator; only newly discovered objects are shared here.
        await Parallel.ForEachAsync(groups, parallel, async (pair, token) =>
        {
            var (id, hidden) = pair;
            var membership = inventory.Groups[id];
            try
            {
                await foreach (var value in session.ListAsync($"groups/{id}/members?$top=999", token))
                {
                    var member = Id(value);
                    var kind = KindOf(value);
                    membership.Members.Add(member);
                    lock (inventory.Objects)
                        inventory.Observe(new(member, kind, StringProperty(value, "displayName")));
                }
            }
            catch (DirectoryFailure error)
            {
                membership.Incomplete(hidden ? new Msg("graph.hidden-unreadable", error.Message) : Decode(error));
            }
        });

        // Graph v1.0 can omit service principals from /groups/{id}/members.
        // A principal with an unreadable memberOf could belong to any group in the tenant.
        var principals = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var value in session.ListAsync(Principals + FullPage, ct))
            {
                var id = Id(value);
                principals.Add(id);
                inventory.Observe(new(id, ObjectKind.ServicePrincipal, StringProperty(value, "displayName"),
                    Enabled: Enabled(value), HasMetadata: true));
            }
            inventory.EnumeratedKinds.Add(ObjectKind.ServicePrincipal);
        }
        catch (DirectoryFailure error)
        {
            MarkSupplementIncomplete(inventory, error.Message);
        }

        string? supplementFailure = null;
        await Parallel.ForEachAsync(principals, parallel, async (principal, token) =>
        {
            try
            {
                await foreach (var value in session.ListAsync($"servicePrincipals/{principal}/memberOf?$top=999", token))
                {
                    var id = Id(value);
                    if (inventory.Groups.TryGetValue(id, out var membership))
                    {
                        lock (membership.Members) membership.Members.Add(principal);
                    }
                    else if (KindOf(value) == ObjectKind.Group)
                    {
                        lock (inventory.Objects)
                            inventory.Observe(new(id, ObjectKind.Group, StringProperty(value, "displayName")));
                    }
                }
            }
            catch (DirectoryFailure error)
            {
                Interlocked.CompareExchange(ref supplementFailure, error.Message, null);
            }
        });
        if (supplementFailure is not null) MarkSupplementIncomplete(inventory, supplementFailure);
        return inventory;
    }

    /// <summary>
    /// When users last signed in. Read apart from the users, so that a missing permission or licence costs only these dates
    /// and not the sync.
    /// </summary>
    private static async Task ReadSignInsAsync(GraphSession session, DirectoryInventory inventory, CancellationToken ct)
    {
        var dates = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        try
        {
            await foreach (var value in session.ListAsync(SignIns + SignInPage, ct))
                // The other dates of signInActivity also count failed attempts, such as someone guessing passwords.
                dates[Id(value)] = value.TryGetProperty("signInActivity", out var activity) ? TimeProperty(activity, "lastSuccessfulSignInDateTime") : null;
        }
        catch (DirectoryFailure error)
        {
            inventory.SignInError = SignInFailure(error);
            return;
        }
        foreach (var (id, at) in dates)
            if (inventory.Objects.TryGetValue(id, out var user))
                inventory.Objects[id] = user with { LastSignInAt = at };
        inventory.SignInsRead = true;
    }

    private static Msg SignInFailure(DirectoryFailure error) =>
        Decode(error) is { Key: not "graph.forbidden" } other ? new Msg("graph.signins-failed", other) : new Msg("graph.signins-forbidden");

    public async Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(externalId, "D", out var id)) return new(OwnerStatus.Unverified);
        using var client = clients.CreateClient(HttpClientName);
        var session = await ConnectAsync(client, source, fresh: false, ct);
        using var response = await session.ReadAsync($"users/{id:D}?$select=id,accountEnabled,mail", ct, allowMissing: true);
        if (response is null) return new(OwnerStatus.Missing);
        if (Id(response.RootElement) != id.ToString("D")) return new(OwnerStatus.Unverified);
        return DirectoryAddress.Owner(Enabled(response.RootElement), StringProperty(response.RootElement, "mail"));
    }

    private static void MarkSupplementIncomplete(DirectoryInventory inventory, string error)
    {
        foreach (var membership in inventory.Groups.Values)
            membership.Incomplete(new Msg("graph.principals-unverified", error));
    }

    private static Msg Decode(DirectoryFailure error) =>
        Msg.TryDecode(error.Message, out var message) ? message! : new Msg("graph.failed");

    private async Task<GraphSession> ConnectAsync(HttpClient client, DirectorySource source, bool fresh, CancellationToken ct)
    {
        if (!Guid.TryParse(source.TenantId, out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(source.ClientId, out _) )
            throw new DirectoryFailure("graph.ids-missing");
        var key = (source.Id, source.Revision);
        if (fresh)
            tokens.TryRemove(key, out _);
        await TokenAsync(client, source, key, ct);
        return new GraphSession(client, token => TokenAsync(client, source, key, token), tenant, clock, throttle);
    }

    /// <summary>A cached application token, renewed five minutes before expiry so long syncs and lookups reuse it.</summary>
    private async Task<string> TokenAsync(HttpClient client, DirectorySource source, (long, long) key, CancellationToken ct)
    {
        if (tokens.TryGetValue(key, out var cached) && cached.ExpiresAt - clock.GetUtcNow() > TimeSpan.FromMinutes(5))
            return cached.Value;
        var (value, lifetime) = await RequestTokenAsync(client, source, ct);
        tokens[key] = new CachedToken(value, clock.GetUtcNow() + lifetime);
        return value;
    }

    /// <summary>A new application token for an app registration that is not a directory source, such as the one that sends mail.</summary>
    internal async Task<(string Token, TimeSpan Lifetime)> AppTokenAsync(DirectorySource application, CancellationToken ct)
    {
        using var client = clients.CreateClient(HttpClientName);
        return await RequestTokenAsync(client, application, ct);
    }

    private async Task<(string Token, TimeSpan Lifetime)> RequestTokenAsync(HttpClient client, DirectorySource source, CancellationToken ct)
    {
        if (!Guid.TryParse(source.TenantId, out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(source.ClientId, out var application) || application == Guid.Empty)
            throw new DirectoryFailure("graph.ids-missing");
        var authority = new Uri($"https://login.microsoftonline.com/{tenant:D}/oauth2/v2.0/token");
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = application.ToString("D"), ["scope"] = GraphRoot.GetLeftPart(UriPartial.Authority) + "/.default",
            ["grant_type"] = "client_credentials"
        };
        AddCredential(fields, source, application, authority);

        using var request = new HttpRequestMessage(HttpMethod.Post, authority) { Content = new FormUrlEncodedContent(fields) };
        using var response = await SendAsync(client, request, ct);
        if (!response.IsSuccessStatusCode)
            throw new DirectoryFailure(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                ? "graph.auth-throttled" : response.StatusCode >= HttpStatusCode.InternalServerError ? "graph.failed" : "graph.auth-failed");
        using var document = await ReadJsonAsync(response, ct);
        var token = StringProperty(document.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new DirectoryFailure("graph.no-token");
        var seconds = document.RootElement.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number &&
            expires.TryGetInt32(out var value) ? value : 3600;
        return (token, TimeSpan.FromSeconds(Math.Clamp(seconds, 300, 86400)));
    }

    /// <summary>
    /// Exchanges the code of a sign-in for the ID token, with the source's own credential. The token is not checked here.
    /// </summary>
    internal async Task<string> RedeemAsync(DirectorySource source, string code, string verifier, string redirectUri, CancellationToken ct)
    {
        if (!Guid.TryParse(source.TenantId, out var tenant) || !Guid.TryParse(source.ClientId, out var application))
            throw new DirectoryFailure("graph.ids-missing");
        var authority = new Uri($"https://login.microsoftonline.com/{tenant:D}/oauth2/v2.0/token");
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = application.ToString("D"), ["grant_type"] = "authorization_code", ["code"] = code,
            ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier, ["scope"] = "openid profile email"
        };
        AddCredential(fields, source, application, authority);
        using var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, authority) { Content = new FormUrlEncodedContent(fields) };
        using var response = await SendAsync(client, request, ct);
        if (!response.IsSuccessStatusCode)
            throw new DirectoryFailure("graph.auth-failed");
        using var document = await ReadJsonAsync(response, ct);
        return StringProperty(document.RootElement, "id_token") ?? throw new DirectoryFailure("graph.no-token");
    }

    /// <summary>Whether the account may be used right now and which of these groups it is in, directly or through other groups.</summary>
    internal async Task<AccountAccess> CheckAccessAsync(DirectorySource source, string subject, IReadOnlyCollection<string> groups, CancellationToken ct)
    {
        if (!Guid.TryParseExact(subject, "D", out var id))
            return AccountAccess.None;
        using var client = clients.CreateClient(HttpClientName);
        var session = await ConnectAsync(client, source, fresh: false, ct);
        using var user = await session.ReadAsync($"users/{id:D}?$select=id,accountEnabled,displayName,mail,userPrincipalName", ct, allowMissing: true);
        if (user is null || Id(user.RootElement) != id.ToString("D") || Enabled(user.RootElement) is not true)
            return AccountAccess.None;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in groups.Chunk(20))
        {
            if (await MemberOfAsync(session, id, batch, ct) is { } members)
                found.UnionWith(members);
            else
                // One deleted group makes Graph refuse the whole batch. The others must still count.
                foreach (var group in batch)
                    found.UnionWith(await MemberOfAsync(session, id, [group], ct) ?? []);
        }
        return new AccountAccess(true, StringProperty(user.RootElement, "displayName"),
            StringProperty(user.RootElement, "mail") ?? StringProperty(user.RootElement, "userPrincipalName"), groups.Where(found.Contains).ToArray());
    }

    private static async Task<string[]?> MemberOfAsync(GraphSession session, Guid user, string[] groups, CancellationToken ct)
    {
        using var answer = await session.PostAsync($"users/{user:D}/checkMemberGroups", new { groupIds = groups }, ct);
        return answer is null ? null : Items(answer).Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new DirectoryFailure("graph.invalid-id")).ToArray();
    }

    private void AddCredential(Dictionary<string, string> fields, DirectorySource source, Guid application, Uri authority)
    {
        var secret = OpenSecret(source.Secret);
        if (!string.IsNullOrWhiteSpace(source.CertificatePath))
        {
            fields["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            fields["client_assertion"] = CertificateAssertion(source.CertificatePath, secret, application, authority);
        }
        else if (!string.IsNullOrEmpty(secret)) fields["client_secret"] = secret;
        else throw new DirectoryFailure("graph.no-credential");
    }

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt);

    private string? OpenSecret(string? ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return null;
        try { return secrets.Unprotect(ciphertext); }
        catch (CryptographicException) { throw new DirectoryFailure("graph.secret-unreadable"); }
    }

    private string CertificateAssertion(string path, string? password, Guid application, Uri authority)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.EphemeralKeySet);
            using var key = certificate.GetRSAPrivateKey();
            if (key is null) throw new DirectoryFailure("graph.certificate-rsa");
            var now = clock.GetUtcNow();
            var header = new Dictionary<string, string>
            {
                ["alg"] = "PS256", ["typ"] = "JWT",
                ["x5t#S256"] = Base64Url.EncodeToString(certificate.GetCertHash(HashAlgorithmName.SHA256))
            };
            var claims = new
            {
                aud = authority.AbsoluteUri, iss = application, sub = application, jti = Guid.NewGuid(),
                nbf = now.AddSeconds(-30).ToUnixTimeSeconds(), iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(5).ToUnixTimeSeconds()
            };
            var unsigned = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(header)) + "." +
                Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
            return unsigned + "." + Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(unsigned),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new DirectoryFailure("graph.certificate-unusable");
        }
    }

    private static async Task<string?> FirstIdAsync(GraphSession session, string path, CancellationToken ct)
    {
        await foreach (var value in session.ListAsync(path, ct)) return Id(value);
        return null;
    }

    private static JsonElement.ArrayEnumerator Items(JsonDocument? document)
    {
        if (document?.RootElement is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("value", out var items) && items.ValueKind == JsonValueKind.Array)
            return items.EnumerateArray();
        throw new DirectoryFailure("graph.invalid-collection");
    }

    private static string Id(JsonElement value) => Guid.TryParseExact(StringProperty(value, "id"), "D", out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new DirectoryFailure("graph.invalid-id");

    private static string? StringProperty(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;

    private static DateTimeOffset? TimeProperty(JsonElement value, string name) =>
        DateTimeOffset.TryParse(StringProperty(value, name), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) && at.Year > 1601 ? at : null;

    /// <summary>The AD SID of an object Entra Connect or Cloud Sync still writes; a converted one is no longer a copy.</summary>
    private static string? SyncedSid(JsonElement value) =>
        value.TryGetProperty("onPremisesSyncEnabled", out var sync) && sync.ValueKind == JsonValueKind.True
            ? StringProperty(value, "onPremisesSecurityIdentifier") : null;

    private static bool? Enabled(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("accountEnabled", out var entry) ? entry.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => null
        } : null;

    private static ObjectKind KindOf(JsonElement value) => StringProperty(value, "@odata.type") switch
    {
        "#microsoft.graph.group" => ObjectKind.Group,
        "#microsoft.graph.user" => ObjectKind.User,
        "#microsoft.graph.device" => ObjectKind.Device,
        "#microsoft.graph.servicePrincipal" => ObjectKind.ServicePrincipal,
        _ => ObjectKind.Other
    };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await client.SendAsync(request, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new DirectoryFailure("graph.timeout"); }
        catch (HttpRequestException)
        { throw new DirectoryFailure("graph.unreachable"); }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (Exception error) when (error is JsonException or IOException)
        { throw new DirectoryFailure("graph.invalid-response"); }
    }

    /// <summary>How often a request that timed out, lost its connection or met a Graph gateway error is tried again.</summary>
    internal const int TransientRetries = 2;
    /// <summary>The pause before the first retry; the second waits twice as long.</summary>
    internal static readonly TimeSpan TransientPause = TimeSpan.FromSeconds(3);

    private sealed class GraphSession(HttpClient client, Func<CancellationToken, Task<string>> token, Guid tenant, TimeProvider clock, GraphThrottle throttle)
    {
        public async IAsyncEnumerable<JsonElement> ListAsync(string path,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var uri = new Uri(GraphRoot, path);
            var visited = new HashSet<Uri>();
            while (true)
            {
                if (!visited.Add(uri)) throw new DirectoryFailure("graph.repeated-link");
                using var document = await SendAsync(uri, null, ct, false);
                foreach (var item in Items(document)) yield return item;
                var root = document!.RootElement;
                if (!root.TryGetProperty("@odata.nextLink", out var next) || next.ValueKind == JsonValueKind.Null) yield break;
                if (next.ValueKind != JsonValueKind.String || !Uri.TryCreate(next.GetString(), UriKind.Absolute, out var nextUri) ||
                    nextUri.Scheme != Uri.UriSchemeHttps || !nextUri.IsDefaultPort || nextUri.Host != GraphHost ||
                    nextUri.UserInfo.Length != 0 || nextUri.Fragment.Length != 0 ||
                    !nextUri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
                    throw new DirectoryFailure("graph.invalid-link");
                uri = nextUri;
            }
        }

        public Task<JsonDocument?> ReadAsync(string path, CancellationToken ct, bool allowMissing = false) =>
            SendAsync(new Uri(GraphRoot, path), null, ct, allowMissing);

        /// <summary>A read that Graph wants as a POST. Null when Graph does not know an object it names.</summary>
        public Task<JsonDocument?> PostAsync(string path, object body, CancellationToken ct) =>
            SendAsync(new Uri(GraphRoot, path), body, ct, allowMissing: true);

        private async Task<JsonDocument?> SendAsync(Uri uri, object? body, CancellationToken ct, bool allowMissing)
        {
            var transient = 0;
            for (var attempt = 0; ; attempt++)
            {
                await throttle.WaitAsync(tenant, ct);
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
                // Text rather than a stream, so the request carries its length; some proxies refuse one without.
                if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct));
                HttpResponseMessage sent;
                try { sent = await client.SendAsync(request, ct); }
                catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // A slow page or a dropped connection is usually gone on the next try; one of them must not fail the sync.
                    if (transient++ < TransientRetries)
                    {
                        await Task.Delay(TransientPause * transient, clock, ct);
                        continue;
                    }
                    throw new DirectoryFailure(error is HttpRequestException ? "graph.unreachable" : "graph.timeout");
                }
                using var response = sent;
                if (response.IsSuccessStatusCode) return await ReadJsonAsync(response, ct);
                if (response.StatusCode is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout &&
                    transient++ < TransientRetries)
                {
                    await Task.Delay(TransientPause * transient, clock, ct);
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    var now = clock.GetUtcNow();
                    var retry = response.Headers.RetryAfter;
                    var until = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.FromSeconds(2 << attempt));
                    throttle.Pause(tenant, until);
                    if (attempt < 2) continue;
                    throw new DirectoryFailure("graph.throttled");
                }
                if (allowMissing && (response.StatusCode == HttpStatusCode.NotFound || body is not null && response.StatusCode == HttpStatusCode.BadRequest)) return null;
                throw new DirectoryFailure(response.StatusCode switch
                {
                    HttpStatusCode.Forbidden => "graph.forbidden",
                    HttpStatusCode.Unauthorized => "graph.unauthorized",
                    HttpStatusCode.NotFound => "graph.not-found",
                    _ => "graph.failed"
                });
            }
        }
    }
}

/// <param name="Groups">The groups asked about that the account is in.</param>
internal sealed record AccountAccess(bool Active, string? Name, string? Address, string[] Groups)
{
    public static readonly AccountAccess None = new(false, null, null, []);
}

internal sealed class GraphThrottle(TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> pauses = new();

    public void Pause(Guid tenant, DateTimeOffset until) =>
        pauses.AddOrUpdate(tenant, static (_, next) => next, static (_, current, next) => current > next ? current : next, until);

    public async Task WaitAsync(Guid tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (pauses.TryGetValue(tenant, out var until))
        {
            var delay = until - clock.GetUtcNow();
            if (delay <= TimeSpan.Zero)
            {
                pauses.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(tenant, until));
                continue;
            }
            await Task.Delay(delay < TimeSpan.FromMinutes(5) ? delay : TimeSpan.FromMinutes(5), clock, ct);
        }
    }
}
