using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;

namespace Acre.Directory;

/// <summary>
/// The HTTP side of the application connectors (Abacus, Secret Server, d.velop): the configured base address, bearer tokens,
/// retries on 429 and errors as localizable <see cref="DirectoryFailure"/>s. Only GET requests go to the API; the token
/// request is the only POST. Responses are never followed to another host.
/// </summary>
internal static class AppApi
{
    internal const string HttpClientName = "Acre.Directory.Apps";
    /// <summary>How often a throttled request is retried before the sync reports it.</summary>
    internal const int MaxRetries = 3;

    /// <summary>The configured address as an absolute HTTPS URI ending in "/", or a failure naming what is wrong with it.</summary>
    public static Uri BaseUri(DirectorySource source) =>
        TryBaseUri(source.BaseUrl, out var uri) ? uri : throw new DirectoryFailure("app.url-invalid");

    public static bool TryBaseUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0)
            return false;
        var text = parsed.GetLeftPart(UriPartial.Path);
        uri = new Uri(text.EndsWith('/') ? text : text + "/");
        return true;
    }

    /// <summary>The normalized form stored for a base address: no trailing slash.</summary>
    public static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : TryBaseUri(value, out var uri) ? uri.AbsoluteUri.TrimEnd('/') : throw new UserError("err.source-url");

    public static string? OpenSecret(SecretBox secrets, string? ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return null;
        try { return secrets.Unprotect(ciphertext); }
        catch (CryptographicException) { throw new DirectoryFailure("app.secret-unreadable"); }
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new DirectoryFailure("app.timeout"); }
        catch (HttpRequestException) { throw new DirectoryFailure("app.unreachable"); }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (Exception error) when (error is JsonException or IOException)
        { throw new DirectoryFailure("app.invalid-response"); }
    }

    public static DirectoryFailure StatusFailure(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => new DirectoryFailure("app.unauthorized"),
        HttpStatusCode.Forbidden => new DirectoryFailure("app.forbidden"),
        HttpStatusCode.NotFound => new DirectoryFailure("app.not-found"),
        HttpStatusCode.TooManyRequests => new DirectoryFailure("app.throttled"),
        _ => new DirectoryFailure("app.failed", (int)status)
    };

    public static string? String(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;

    public static bool? Bool(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var entry) ? entry.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => null
        } : null;

    /// <summary>A numeric ID, also when the API sends it as a string.</summary>
    public static long? Number(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var entry)) return null;
        if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt64(out var number)) return number;
        return entry.ValueKind == JsonValueKind.String && long.TryParse(entry.GetString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out number) ? number : null;
    }

    public static string? Text(string? value, int max = 400)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length <= max ? text : text[..max];
    }
}

/// <summary>A signed-in API session with automatic token renewal and polite retries.</summary>
internal sealed class AppSession(HttpClient client, Uri root, Func<bool, CancellationToken, Task<string>> token, TimeProvider clock,
    Action<HttpRequestHeaders>? headers = null)
{
    public Uri Root => root;

    /// <summary>GETs a path below the base address. Returns null for 404 when <paramref name="allowMissing"/> is set.</summary>
    public async Task<(JsonDocument? Document, HttpResponseHeaders? Headers)> GetAsync(string path, CancellationToken ct, bool allowMissing = false)
    {
        var uri = new Uri(root, path);
        var renewed = false;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(false, ct));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            headers?.Invoke(request.Headers);
            using var response = await AppApi.SendAsync(client, request, ct);
            if (response.IsSuccessStatusCode)
                return (await AppApi.ReadJsonAsync(response, ct), response.Headers);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !renewed)
            {
                // The token may have expired early, for example after a server restart.
                renewed = true;
                await token(true, ct);
                continue;
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < AppApi.MaxRetries)
            {
                var retry = response.Headers.RetryAfter;
                var wait = retry?.Delta ?? (retry?.Date is { } date ? date - clock.GetUtcNow() : TimeSpan.FromSeconds(2 << attempt));
                await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : wait, clock, ct);
                continue;
            }
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return (null, null);
            throw AppApi.StatusFailure(response.StatusCode);
        }
    }
}

/// <summary>Bearer tokens per source and configuration revision, renewed shortly before they expire.</summary>
internal sealed class AppTokens(TimeProvider clock)
{
    private readonly ConcurrentDictionary<(long Source, long Revision), (string Value, DateTimeOffset ExpiresAt)> tokens = new();
    private readonly ConcurrentDictionary<(long Source, long Revision), SemaphoreSlim> gates = new();

    public async Task<string> GetAsync(DirectorySource source, bool renew, Func<CancellationToken, Task<(string Token, TimeSpan Lifetime)>> request,
        CancellationToken ct)
    {
        var key = (source.Id, source.Revision);
        if (!renew && Fresh(key) is { } cached)
            return cached;
        var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!renew && Fresh(key) is { } again)
                return again;
            var (value, lifetime) = await request(ct);
            // Renew a little early so a long sync never sends an expired token; short-lived tokens renew halfway.
            var margin = lifetime > TimeSpan.FromMinutes(4) ? TimeSpan.FromMinutes(2) : lifetime / 2;
            tokens[key] = (value, clock.GetUtcNow() + lifetime - margin);
            return value;
        }
        finally { gate.Release(); }
    }

    public void Forget(DirectorySource source) => tokens.TryRemove((source.Id, source.Revision), out _);

    private string? Fresh((long, long) key) =>
        tokens.TryGetValue(key, out var cached) && cached.ExpiresAt > clock.GetUtcNow() ? cached.Value : null;

    public static TimeSpan Lifetime(JsonElement root)
    {
        var seconds = AppApi.Number(root, "expires_in") ?? 600;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 60, 86400));
    }
}
