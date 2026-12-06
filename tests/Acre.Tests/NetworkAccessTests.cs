using System.Net;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>The administration network list, client addresses behind reverse proxies and the gate in front of the console.</summary>
public sealed class NetworkAccessTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private ServiceProvider? services;

    private static IPAddress Ip(string value) => IPAddress.Parse(value);

    [Fact]
    public void Lists_accept_addresses_ranges_and_comments_but_no_lenient_or_widened_entries()
    {
        var networks = NetworkList.Parse("10.20.0.0/16 # office\n192.0.2.7\r\n2001:db8:1200::/48, 10.20.0.0/16\n\n# vpn\n198.51.100.0/24");
        Assert.Equal(["10.20.0.0/16", "192.0.2.7/32", "2001:db8:1200::/48", "198.51.100.0/24"], networks.Select(n => n.ToString()));
        Assert.Empty(NetworkList.Parse("  \n# nothing yet\n"));
        Assert.Null(NetworkList.Normalize("# nothing yet"));
        Assert.Equal("10.0.0.0/8 # lan\n\n192.0.2.1", NetworkList.Normalize("  10.0.0.0/8 # lan \r\n\r\n192.0.2.1\n"));

        Assert.Equal("err.network-invalid", Assert.Throws<UserError>(() => NetworkList.Parse("10.1")).Text.Key);
        Assert.Equal("err.network-invalid", Assert.Throws<UserError>(() => NetworkList.Parse("10.0.0.0/33")).Text.Key);
        Assert.Equal("err.network-invalid", Assert.Throws<UserError>(() => NetworkList.Parse("intranet.example.test")).Text.Key);
        Assert.Equal("err.network-invalid", Assert.Throws<UserError>(() => NetworkList.Parse("fe80::1%eth0")).Text.Key);
        var widened = Assert.Throws<UserError>(() => NetworkList.Parse("10.1.2.3/8")).Text;
        Assert.Equal("err.network-host-bits", widened.Key);
        Assert.Equal("10.0.0.0/8", widened.Args[1]);
        Assert.Equal("err.network-many", Assert.Throws<UserError>(() =>
            NetworkList.Parse(string.Join('\n', Enumerable.Range(1, 101).Select(i => $"10.0.{i}.0/24")))).Text.Key);
    }

    [Fact]
    public void An_IPv4_client_on_a_dual_stack_socket_matches_IPv4_ranges()
    {
        var networks = NetworkList.Parse("10.20.0.0/16");
        Assert.True(NetworkList.Contains(networks, Ip("::ffff:10.20.3.4")));
        Assert.False(NetworkList.Contains(networks, Ip("10.21.0.1")));
        Assert.False(NetworkList.Contains(networks, null));
    }

    [Fact]
    public void Forwarded_addresses_count_only_from_trusted_proxies_and_only_right_of_the_first_untrusted_hop()
    {
        var proxies = NetworkList.Parse("172.20.0.0/24\n2001:db8::10");
        var proxy = Ip("172.20.0.10");

        // Without a trusted peer the header is ignored, whatever it claims.
        Assert.Equal(Ip("203.0.113.9"), ClientAddress.Resolve(Ip("203.0.113.9"), proxies, "10.20.0.5"));
        Assert.Equal(Ip("203.0.113.9"), ClientAddress.Resolve(Ip("203.0.113.9"), [], "10.20.0.5"));
        // The proxy appends the address it saw; what the client sent itself stays to the left and is not believed.
        Assert.Equal(Ip("203.0.113.9"), ClientAddress.Resolve(proxy, proxies, "10.20.0.5, 203.0.113.9"));
        Assert.Equal(Ip("203.0.113.9"), ClientAddress.Resolve(proxy, proxies, new StringValues(["10.20.0.5", "203.0.113.9"])));
        // Chained proxies are skipped; ports and brackets as some proxies write them are understood.
        Assert.Equal(Ip("10.20.0.5"), ClientAddress.Resolve(proxy, proxies, "10.20.0.5:51234, 172.20.0.11"));
        Assert.Equal(Ip("2001:db8:1200::5"), ClientAddress.Resolve(Ip("2001:db8::10"), proxies, "[2001:db8:1200::5]:443"));
        // No header or an unreadable entry leaves the proxy itself as the client.
        Assert.Equal(proxy, ClientAddress.Resolve(proxy, proxies, StringValues.Empty));
        Assert.Equal(proxy, ClientAddress.Resolve(proxy, proxies, "unknown"));
        Assert.Equal(Ip("10.20.0.5"), ClientAddress.Resolve(Ip("::ffff:172.20.0.10"), proxies, "10.20.0.5"));
    }

    [Theory]
    [InlineData("/Admin", false)]
    [InlineData("/admin/groups", false)]
    [InlineData("/Admin/api/people", false)]
    [InlineData("/Account/Login", false)]
    [InlineData("/Setup", false)]
    [InlineData("/Review", true)]
    [InlineData("/Review/Group/5", true)]
    [InlineData("/health/ready", true)]
    [InlineData("/brand/theme.css", true)]
    [InlineData("/AdminX", true)]
    public async Task Outside_the_allowed_networks_only_the_administration_disappears(string path, bool reachable)
    {
        var gate = Gate();
        gate.Load("10.20.0.0/16", "172.20.0.10");
        var (status, client) = await RunAsync(gate, path, "203.0.113.9");
        Assert.Equal(reachable ? 200 : 404, status);
        Assert.Equal(Ip("203.0.113.9"), client);

        (status, client) = await RunAsync(gate, path, "172.20.0.10", "10.20.4.4");
        Assert.Equal(200, status);
        Assert.Equal(Ip("10.20.4.4"), client);
    }

    [Fact]
    public async Task An_empty_list_or_the_emergency_variable_lets_every_network_in()
    {
        var open = Gate();
        Assert.Equal(200, (await RunAsync(open, "/Admin", "203.0.113.9")).Status);

        var ignored = Gate(ignore: true);
        ignored.Load("10.20.0.0/16", null);
        Assert.True(ignored.Ignored);
        Assert.Equal(200, (await RunAsync(ignored, "/Admin", "203.0.113.9")).Status);
    }

    [DatabaseFact]
    public async Task Saving_refuses_a_list_that_locks_out_the_administrator_saving_it()
    {
        await postgres.StartAsync();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddSingleton(TimeProvider.System);
        collection.AddSingleton<NetworkAccess>();
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AccessSettings>();
        services = collection.BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
            await db.Database.MigrateAsync();
            db.Settings.Add(new Settings { FallbackEmail = "fallback@example.test", BaseUrl = "https://acre.example.test" });
            await db.SaveChangesAsync();
        }
        var access = services.GetRequiredService<NetworkAccess>();
        var proxy = Ip("172.20.0.10");

        async Task<bool> SaveAsync(string? admin, string? proxies, string forwardedFor)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AccessSettings>()
                .SaveAsync(admin, proxies, proxy, forwardedFor, "admin:test", CancellationToken.None);
        }

        // Behind an untrusted proxy the administrator is the proxy, which is not in the list.
        var locked = await Assert.ThrowsAsync<UserError>(() => SaveAsync("10.20.0.0/16", null, "10.20.4.4"));
        Assert.Equal("err.network-self", locked.Text.Key);
        Assert.Equal("172.20.0.10", locked.Text.Args[0]);
        Assert.Empty(access.AdminNetworks);

        Assert.True(await SaveAsync("10.20.0.0/16 # office", "172.20.0.10", "10.20.4.4"));
        Assert.False(await SaveAsync("10.20.0.0/16 # office", "172.20.0.10", "10.20.4.4"));
        Assert.Equal(["10.20.0.0/16"], access.AdminNetworks.Select(n => n.ToString()));
        Assert.Equal(["172.20.0.10/32"], access.TrustedProxies.Select(n => n.ToString()));

        // A restart reads the stored lists, and the history names what was allowed.
        access.Load(null, null);
        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AccessSettings>().LoadAsync(CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
            Assert.Equal("10.20.0.0/16 # office", (await db.Settings.SingleAsync()).AdminNetworks);
            Assert.Equal(["access.admin-networks:10.20.0.0/16", "access.trusted-proxies:172.20.0.10/32"],
                await db.Audit.OrderBy(a => a.Action).Select(a => a.Action + ":" + a.Target).ToListAsync());
        }
        Assert.Equal(["10.20.0.0/16"], access.AdminNetworks.Select(n => n.ToString()));

        // Clearing the list lifts the restriction.
        Assert.True(await SaveAsync("", "172.20.0.10", "203.0.113.9"));
        Assert.Empty(access.AdminNetworks);
    }

    private static NetworkAccess Gate(bool ignore = false) => new(
        new ConfigurationBuilder().AddInMemoryCollection(ignore ? [new("Acre:IgnoreAdminNetworks", "true")] : []).Build(),
        TimeProvider.System, NullLogger<NetworkAccess>.Instance);

    private static async Task<(int Status, IPAddress? Client)> RunAsync(NetworkAccess gate, string path, string peer, string? forwardedFor = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = Ip(peer);
        if (forwardedFor is not null)
            context.Request.Headers[ClientAddress.ForwardedFor] = forwardedFor;
        IPAddress? seen = null;
        await gate.InvokeAsync(context, c =>
        {
            seen = c.Connection.RemoteIpAddress;
            c.Response.StatusCode = 200;
            return Task.CompletedTask;
        });
        return (context.Response.StatusCode, seen ?? context.Connection.RemoteIpAddress);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (services is not null)
            await services.DisposeAsync();
        await postgres.DisposeAsync();
    }
}
