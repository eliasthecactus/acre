using System.Net;
using System.Text;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Acre.Tests;

/// <summary>What AD and Entra say about an account: its SID, last sign-in, creation and expiry.</summary>
public sealed class AccountDetailsTests
{
    private const string Kim = "11111111-2222-3333-4444-555555555555", Max = "22222222-2222-3333-4444-555555555555";
    private readonly SecretBox secrets = new(new EphemeralDataProtectionProvider());

    [Theory]
    [InlineData("0", null)]
    [InlineData("9223372036854775807", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("-1", null)]
    [InlineData("133497936000000000", "2024-01-15T12:00:00Z")]
    public void A_file_time_of_never_is_no_date(string? value, string? expected)
    {
        var at = AdDsConnector.FileTime(value);
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), at);
        Assert.Equal(TimeSpan.Zero, at?.Offset ?? TimeSpan.Zero);
    }

    [Fact]
    public void The_creation_date_is_read_as_UTC()
    {
        Assert.Equal(new DateTimeOffset(2024, 1, 15, 8, 30, 12, TimeSpan.Zero), AdDsConnector.GeneralizedTime("20240115083012.0Z"));
        Assert.Null(AdDsConnector.GeneralizedTime("yesterday"));
        Assert.Null(AdDsConnector.GeneralizedTime(null));
    }

    [Fact]
    public async Task Active_Directory_gives_all_details_and_an_unreadable_sign_in_date_is_not_never()
    {
        using var directory = new FakeDirectory();
        const string root = "DC=example,DC=test", reader = "CN=reader,DC=example,DC=test";
        byte[] Sid(int parts, byte rid) => [1, (byte)parts, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, 7, 0, 0, 0, .. parts == 3 ? new byte[] { rid, 4, 0, 0 } : []];
        FakeDirectory.Entry User(string id, byte rid, params (string, object)[] more) => new($"CN={rid},{root}",
            [("objectClass", "user"), ("objectGUID", new Guid(id).ToByteArray()), ("objectSid", Sid(3, rid)), ("primaryGroupID", "513"), ("userAccountControl", "512"),
             ("whenCreated", "20240115083012.0Z"), .. more]);
        directory.Entries.Add(new("", ("objectClass", "top"), ("defaultNamingContext", root)));
        directory.Entries.Add(new(root, ("objectClass", "domainDNS"), ("objectSid", Sid(2, 0))));
        directory.Entries.Add(new(reader) { Password = "reader-password" });
        directory.Entries.Add(User(Kim, 100, ("lastLogonTimestamp", "133497936000000000"), ("accountExpires", "133497936000000000")));
        directory.Entries.Add(User(Max, 101, ("accountExpires", "9223372036854775807")));
        var source = new DirectorySource
        {
            Id = 1, Kind = DirectoryKind.AdDs, Host = "localhost", Port = new Uri(directory.Address).Port, SearchBase = root, BindName = reader,
            Secret = secrets.Protect("reader-password"), UseGlobalCatalog = false
        };
        var connector = new AdDsConnector(secrets, directory.Trust);

        var inventory = await connector.ReadAsync(source, default);
        var noon = new DateTimeOffset(2024, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var kim = inventory.Objects[Kim];
        Assert.Equal(("S-1-5-21-7-1124", noon, new DateTimeOffset(2024, 1, 15, 8, 30, 12, TimeSpan.Zero), noon), (kim.Sid, kim.LastSignInAt, kim.CreatedAt, kim.ExpiresAt));
        Assert.Equal((null, null), (inventory.Objects[Max].LastSignInAt, inventory.Objects[Max].ExpiresAt));
        Assert.True(inventory.SignInsRead);

        directory.Hidden = ["lastLogonTimestamp"];
        inventory = await connector.ReadAsync(source, default);
        Assert.Null(inventory.Objects[Kim].LastSignInAt);
        Assert.False(inventory.SignInsRead);
    }

    /// <summary>A tenant with two users, one of them synchronized from AD.</summary>
    private sealed class Tenant : HttpMessageHandler, IHttpClientFactory
    {
        public HttpStatusCode SignIns = HttpStatusCode.OK;
        public readonly List<string> SignInQueries = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            if (uri.Host == "login.microsoftonline.com")
                return Json("""{"access_token":"graph-token","expires_in":3600}""");
            if (uri.AbsolutePath == $"/v1.0/users/{Kim}")
                return Json($$"""{"id":"{{Kim}}","accountEnabled":true}""");
            if (uri.AbsolutePath != "/v1.0/users")
                return Json("""{"value":[]}""");
            if (!query.Contains("signInActivity", StringComparison.Ordinal))
                return Json($$"""
                    {"value":[{"id":"{{Kim}}","displayName":"Kim","accountEnabled":true,"createdDateTime":"2024-01-15T08:30:12Z","onPremisesSyncEnabled":true,"onPremisesSecurityIdentifier":"S-1-5-21-7-1124"},
                    {"id":"{{Max}}","displayName":"Max","accountEnabled":true,"createdDateTime":null,"onPremisesSyncEnabled":null,"onPremisesSecurityIdentifier":"S-1-5-21-7-1125"}]}
                    """);
            SignInQueries.Add(query);
            return SignIns != HttpStatusCode.OK ? Task.FromResult(new HttpResponseMessage(SignIns)) : Json($$"""
                {"value":[{"id":"{{Kim}}","signInActivity":{"lastSignInDateTime":"2026-11-30T00:00:00Z","lastSuccessfulSignInDateTime":"2026-10-01T06:00:00Z"} },
                {"id":"{{Max}}","signInActivity":{"lastSignInDateTime":"2026-11-30T00:00:00Z","lastSuccessfulSignInDateTime":null} }]}
                """);
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Entra_reads_sign_ins_only_when_asked_and_a_missing_licence_does_not_fail_the_sync()
    {
        var tenant = new Tenant();
        var connector = new EntraConnector(tenant, secrets, TimeProvider.System, new GraphThrottle(TimeProvider.System));
        var source = new DirectorySource
        {
            Id = 3, Kind = DirectoryKind.Entra, TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", ClientId = "ffffffff-0000-1111-2222-333333333333",
            Secret = secrets.Protect("client-secret")
        };
        var inventory = await connector.ReadAsync(source, default);
        Assert.Equal(("S-1-5-21-7-1124", new DateTimeOffset(2024, 1, 15, 8, 30, 12, TimeSpan.Zero), null), (inventory.Objects[Kim].Sid, inventory.Objects[Kim].CreatedAt, inventory.Objects[Kim].LastSignInAt));
        // No longer synchronized from AD, so its old SID does not count.
        Assert.Equal((null, null), (inventory.Objects[Max].Sid, inventory.Objects[Max].CreatedAt));
        Assert.Equal((false, null), (inventory.SignInsRead, inventory.SignInError));
        Assert.Empty(tenant.SignInQueries);

        source.ReadSignIns = true;
        await connector.TestAsync(source, default);
        inventory = await connector.ReadAsync(source, default);
        Assert.True(inventory.SignInsRead);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 6, 0, 0, TimeSpan.Zero), inventory.Objects[Kim].LastSignInAt);
        Assert.Equal("S-1-5-21-7-1124", inventory.Objects[Kim].Sid);
        // Only failed attempts: that is not a sign-in.
        Assert.Null(inventory.Objects[Max].LastSignInAt);
        Assert.EndsWith("$top=500", tenant.SignInQueries[^1], StringComparison.Ordinal);

        tenant.SignIns = HttpStatusCode.Forbidden;
        inventory = await connector.ReadAsync(source, default);
        Assert.Equal((false, "graph.signins-forbidden", 2), (inventory.SignInsRead, inventory.SignInError?.Key, inventory.Objects.Count));
        var failure = await Assert.ThrowsAsync<DirectoryFailure>(() => connector.TestAsync(source, default));
        Assert.True(Msg.TryDecode(failure.Message, out var message));
        Assert.Equal("graph.signins-forbidden", message!.Key);
        tenant.SignIns = HttpStatusCode.BadRequest;
        Assert.Equal("graph.signins-failed", (await connector.ReadAsync(source, default)).SignInError?.Key);
    }
}
