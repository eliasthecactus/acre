using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Acre.Infrastructure;
using Microsoft.Extensions.Primitives;

namespace Acre.Web;

/// <summary>
/// The network lists of the access settings: one address or CIDR range per line, with optional "#" comments.
/// </summary>
public static class NetworkList
{
    public const int MaxEntries = 100;
    public const int MaxLength = 8000;

    /// <summary>The ranges of a list; throws a <see cref="UserError"/> naming the first entry that is not one.</summary>
    public static IReadOnlyList<IPNetwork> Parse(string? text)
    {
        var networks = new List<IPNetwork>();
        if (string.IsNullOrWhiteSpace(text))
            return networks;
        if (text.Length > MaxLength)
            throw new UserError("err.network-length", MaxLength);
        foreach (var line in text.Split('\n'))
        {
            var content = line.Split('#', 2)[0];
            foreach (var entry in content.Split([',', ';', ' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                var network = ParseEntry(entry);
                if (!networks.Contains(network))
                    networks.Add(network);
            }
        }
        if (networks.Count > MaxEntries)
            throw new UserError("err.network-many", MaxEntries);
        return networks;
    }

    /// <summary>The list as stored: trimmed lines, comments kept, null when it holds no range.</summary>
    public static string? Normalize(string? text)
    {
        if (Parse(text).Count == 0)
            return null;
        var lines = text!.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.Trim());
        return string.Join('\n', lines).Trim('\n');
    }

    public static bool Contains(IReadOnlyList<IPNetwork> networks, IPAddress? address)
    {
        if (address is null)
            return false;
        address = Plain(address);
        foreach (var network in networks)
            if (network.Contains(address))
                return true;
        return false;
    }

    /// <summary>An IPv4 address that arrived as IPv4-mapped IPv6 is compared as IPv4; scope IDs are dropped.</summary>
    public static IPAddress Plain(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() :
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes()) :
        address;

    /// <summary>The client address of a request as text, for the record of who decided what; null when unknown.</summary>
    public static string? Text(IPAddress? address) => address is null ? null : Plain(address).ToString();

    private static IPNetwork ParseEntry(string entry)
    {
        var parts = entry.Split('/');
        if (parts.Length > 2 || !TryAddress(parts[0], out var address))
            throw new UserError("err.network-invalid", Shorten(entry));
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out prefix) || prefix > bits))
            throw new UserError("err.network-invalid", Shorten(entry));
        var network = Mask(address, prefix);
        // "10.1.2.3/8" is most likely a typo for a single address or a smaller range; do not widen it silently.
        if (!network.Equals(address))
            throw new UserError("err.network-host-bits", Shorten(entry), $"{network}/{prefix}");
        return new IPNetwork(network, prefix);
    }

    /// <summary>Strict address syntax: IPv4 only as four dotted numbers, IPv6 without a zone.</summary>
    internal static bool TryAddress(string text, out IPAddress address)
    {
        address = IPAddress.None;
        if (text.Contains('%', StringComparison.Ordinal) || !IPAddress.TryParse(text, out var parsed))
            return false;
        if (parsed.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3)
            return false;
        address = Plain(parsed);
        return true;
    }

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        return new IPAddress(bytes);
    }

    private static string Shorten(string value) => value.Length <= 60 ? value : value[..60] + "…";
}

/// <summary>Finds the browser's address behind trusted reverse proxies.</summary>
public static class ClientAddress
{
    public const int MaxHops = 20;
    public const string ForwardedFor = "X-Forwarded-For";

    /// <summary>
    /// Walks X-Forwarded-For from the right while the current hop is a trusted proxy. Entries left of the first
    /// untrusted hop were written by the client and are ignored. An entry that is no address ends the walk.
    /// </summary>
    public static IPAddress? Resolve(IPAddress? connection, IReadOnlyList<IPNetwork> proxies, StringValues forwardedFor)
    {
        if (connection is null)
            return null;
        var current = NetworkList.Plain(connection);
        if (proxies.Count == 0 || !NetworkList.Contains(proxies, current))
            return current;
        var hops = new List<string>();
        foreach (var value in forwardedFor)
            if (value is not null)
                hops.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        for (var i = hops.Count - 1; i >= 0 && hops.Count - i <= MaxHops && NetworkList.Contains(proxies, current); i--)
        {
            if (!TryHop(hops[i], out var hop))
                break;
            current = hop;
        }
        return current;
    }

    /// <summary>A hop as proxies write it: an address, optionally with a port ("192.0.2.1:5000", "[2001:db8::1]:443").</summary>
    private static bool TryHop(string text, out IPAddress address)
    {
        if (NetworkList.TryAddress(text.Trim('[', ']'), out address))
            return true;
        if (IPEndPoint.TryParse(text, out var endpoint) && text.Contains(':', StringComparison.Ordinal))
        {
            var host = text.StartsWith('[') ? text[1..text.IndexOf(']', StringComparison.Ordinal)] : text[..text.LastIndexOf(':')];
            return NetworkList.TryAddress(host, out address);
        }
        return false;
    }
}

/// <summary>What Acre learned about the request's origin: the TCP peer and the address it treats as the client.</summary>
public sealed record ClientOrigin(IPAddress? Connection, IPAddress? Client, bool Forwarded);

/// <summary>The networks loaded from the settings. The request pipeline reads them on every request without a query.</summary>
public sealed class NetworkAccess(IConfiguration configuration, TimeProvider time, ILogger<NetworkAccess> logger)
{
    /// <summary>Paths that only administrators use: the console, its sign-in and the initial setup.</summary>
    private static readonly string[] AdminPaths = ["/Admin", "/Account", "/Setup"];
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(15);

    private volatile Lists lists = new([], []);
    private readonly ConcurrentDictionary<IPAddress, DateTimeOffset> logged = new();

    private sealed record Lists(IReadOnlyList<IPNetwork> Admin, IReadOnlyList<IPNetwork> Proxies);

    /// <summary>Set with Acre__IgnoreAdminNetworks=true to reach a console that the network list locks out.</summary>
    public bool Ignored => configuration.GetValue<bool>("Acre:IgnoreAdminNetworks");
    public IReadOnlyList<IPNetwork> AdminNetworks => lists.Admin;
    public IReadOnlyList<IPNetwork> TrustedProxies => lists.Proxies;

    public void Load(string? adminNetworks, string? trustedProxies) =>
        lists = new(NetworkList.Parse(adminNetworks), NetworkList.Parse(trustedProxies));

    public static bool IsAdminPath(PathString path) =>
        AdminPaths.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    public bool Allows(IPAddress? client) =>
        Ignored || AdminNetworks.Count == 0 || NetworkList.Contains(AdminNetworks, client);

    /// <summary>
    /// Replaces the connection address with the client behind trusted proxies, so rate limits and logs see the browser,
    /// then answers 404 on administration paths from outside the allowed networks.
    /// </summary>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var connection = context.Connection.RemoteIpAddress;
        var current = lists;
        var client = ClientAddress.Resolve(connection, current.Proxies, context.Request.Headers[ClientAddress.ForwardedFor]);
        context.Features.Set(new ClientOrigin(connection, client, client is not null && connection is not null && !client.Equals(NetworkList.Plain(connection))));
        context.Connection.RemoteIpAddress = client;
        if (IsAdminPath(context.Request.Path) && !Allows(client))
        {
            Rejected(client, context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next(context);
    }

    private void Rejected(IPAddress? client, PathString path)
    {
        var now = time.GetUtcNow();
        var key = client ?? IPAddress.None;
        if (logged.TryGetValue(key, out var last) && now - last < LogInterval)
            return;
        if (logged.Count > 1000)
            logged.Clear();
        logged[key] = now;
        logger.LogWarning("Refused {Path} from {Client}: the address is outside the allowed administration networks.", path.Value, client);
    }
}
