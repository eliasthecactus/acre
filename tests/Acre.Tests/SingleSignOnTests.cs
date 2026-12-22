using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

public sealed class SignInTicketTests
{
    private readonly SignInTickets tickets = new(new EphemeralDataProtectionProvider());

    private DefaultHttpContext Stored(SignInTicket ticket)
    {
        var first = new DefaultHttpContext();
        tickets.Store(first, ticket);
        var next = new DefaultHttpContext();
        next.Request.Headers.Cookie = first.Response.Headers.SetCookie.ToString().Split(';')[0];
        return next;
    }

    [Fact]
    public void An_answer_only_counts_with_the_state_of_this_browser()
    {
        var ticket = SignInTicket.Create(1, "/Admin/Groups");
        Assert.Equal(ticket, tickets.Take(Stored(ticket), ticket.State));
        Assert.Null(tickets.Take(Stored(ticket), "other"));
        Assert.Null(tickets.Take(Stored(ticket), null));
        Assert.Null(tickets.Take(new DefaultHttpContext(), ticket.State));
        var used = Stored(ticket);
        tickets.Take(used, "other");
        Assert.Contains("expires=Thu, 01 Jan 1970", used.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public void The_higher_role_wins()
    {
        SignInGroup[] groups = [new() { ExternalId = "a", Role = ConsoleRole.Maintainer }, new() { ExternalId = "b", Role = ConsoleRole.Admin }];
        Assert.Equal(ConsoleRole.Admin, SsoAccess.RoleOf(["a", "b"], groups));
        Assert.Equal(ConsoleRole.Maintainer, SsoAccess.RoleOf(["a", "c"], groups));
        Assert.Null(SsoAccess.RoleOf(["c", "B"], groups));
    }

    [Theory]
    [InlineData("Example.com, @example.org", "example.com,example.org")]
    [InlineData("  ", null)]
    public void Domains_are_normalized(string value, string? expected) => Assert.Equal(expected, SsoSettings.Domains(value));

    [Theory]
    [InlineData(" https://id.example.com/realms/a/ ", "https://id.example.com/realms/a")]
    [InlineData("https://id.example.com/application/o/acre/.well-known/openid-configuration", "https://id.example.com/application/o/acre")]
    public void Issuer_addresses_are_normalized(string value, string expected) => Assert.Equal(expected, SsoSettings.Authority(value));

    [Theory]
    [InlineData("http://id.example.com")]
    [InlineData("https://id.example.com/?a=b")]
    [InlineData("")]
    public void Only_https_addresses_are_issuers(string value) => Assert.Throws<UserError>(() => SsoSettings.Authority(value));

    [Fact]
    public void Something_else_is_not_a_domain() => Assert.Throws<UserError>(() => SsoSettings.Domains("example.com, a@b.example"));
}

/// <summary>Sign-in through a simulated Microsoft Entra, against a real database and ASP.NET Core Identity.</summary>
public sealed class SingleSignOnTests : IAsyncLifetime
{
    private const string Tenant = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", Client = "ffffffff-0000-4111-8222-333333333333";
    private const string Person = "10000000-0000-4000-8000-000000000001", Address = "first@example.test";
    private const string Admins = "20000000-0000-4000-8000-000000000001", Helpers = "20000000-0000-4000-8000-000000000002";

    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly Clock clock = new();
    private readonly Microsoft microsoft;
    private readonly OpenIdProvider provider;
    private readonly FakeDirectory directory = new();
    private ServiceProvider services = null!;
    private long adminGroup, helperGroup, source;
    private string local = "";

    public SingleSignOnTests() => (microsoft, provider) = (new Microsoft(clock), new OpenIdProvider(clock));

    private sealed class Clients(Microsoft microsoft, OpenIdProvider provider) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == AppApi.HttpClientName ? provider.CreateClient(name) : microsoft.CreateClient(name);
    }

    /// <summary>Behaves like Keycloak or authentik, whose refresh tokens work once.</summary>
    private sealed class OpenIdProvider(TimeProvider time) : FakeApi
    {
        public const string Realm = "https://id.example.test/realms/company";
        private readonly RSA key = RSA.Create(2048);
        private int count;
        public string Issuer = Realm, Subject = "subject-1", Nonce = "", InfoSubject = "";
        public string? Party = "acre", Refresh;
        public string[] Groups = [];
        public bool Renews = true, Disabled, Down, SharedKey, ClaimsInToken = true;
        public Dictionary<string, string> Last = [];

        protected override (HttpStatusCode Status, string Body) Answer(HttpRequestMessage request, string path, string query)
        {
            if (Down)
                throw new HttpRequestException("Connection refused");
            if (path.EndsWith("/openid-configuration", StringComparison.Ordinal))
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    issuer = Issuer, authorization_endpoint = Realm + "/auth", token_endpoint = Realm + "/token", userinfo_endpoint = Realm + "/userinfo", jwks_uri = Realm + "/certs"
                }));
            if (path.EndsWith("/certs", StringComparison.Ordinal))
            {
                var p = key.ExportParameters(false);
                return (HttpStatusCode.OK, $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"k1","n":"{{Base64UrlEncoder.Encode(p.Modulus)}}","e":"{{Base64UrlEncoder.Encode(p.Exponent)}}"}]}""");
            }
            if (path.EndsWith("/userinfo", StringComparison.Ordinal))
                return request.Headers.Authorization?.Parameter == "access"
                    ? (HttpStatusCode.OK, JsonSerializer.Serialize(new { sub = InfoSubject.Length > 0 ? InfoSubject : Subject, name = "First Person", email = Address, groups = Groups }))
                    : (HttpStatusCode.Unauthorized, "{}");
            Last = Form(request);
            if (Last["client_secret"] != "shared-secret-that-is-long-enough")
                return (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
            if (Disabled || (Last["grant_type"] == "refresh_token" ? Last["refresh_token"] != Refresh : Last["code"] != "good"))
                return (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
            Refresh = Renews ? $"refresh-{++count}" : null;
            return (HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = "access", id_token = Token(), refresh_token = Refresh }));
        }

        private string Token()
        {
            var claims = new Dictionary<string, object> { ["sub"] = Subject, ["nonce"] = Nonce };
            if (Party is not null) claims["azp"] = Party;
            if (ClaimsInToken) (claims["groups"], claims["email"], claims["name"]) = (Groups, Address, "First Person");
            return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer, Audience = "acre", NotBefore = time.GetUtcNow().UtcDateTime, Expires = time.GetUtcNow().AddMinutes(5).UtcDateTime, Claims = claims,
                SigningCredentials = SharedKey
                    ? new SigningCredentials(new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("shared-secret-that-is-long-enough")), SecurityAlgorithms.HmacSha256)
                    : new SigningCredentials(new RsaSecurityKey(key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256)
            });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
    }

    /// <summary>The token endpoint, the metadata and the parts of Graph that a sign-in needs.</summary>
    private sealed class Microsoft(TimeProvider time) : FakeApi
    {
        private readonly RSA key = RSA.Create(2048), foreign = RSA.Create(2048);
        public HashSet<string> MemberOf { get; } = [];
        public HashSet<string> Deleted { get; } = [];
        public bool Enabled = true, Down, WrongKey;
        public string Nonce = "", Audience = Client, Issuer = Tenant, TenantClaim = Tenant;
        public TimeSpan Age;
        public Dictionary<string, string> LastCode = [];

        protected override (HttpStatusCode Status, string Body) Answer(HttpRequestMessage request, string path, string query)
        {
            if (path.EndsWith("/openid-configuration", StringComparison.Ordinal))
                return (HttpStatusCode.OK, $$"""{"issuer":"https://login.microsoftonline.com/{{Tenant}}/v2.0","jwks_uri":"https://login.microsoftonline.com/{{Tenant}}/keys"}""");
            if (path.EndsWith("/keys", StringComparison.Ordinal))
            {
                var p = key.ExportParameters(false);
                return (HttpStatusCode.OK, $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"k1","n":"{{Base64UrlEncoder.Encode(p.Modulus)}}","e":"{{Base64UrlEncoder.Encode(p.Exponent)}}"}]}""");
            }
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                var form = Form(request);
                if (form["grant_type"] != "authorization_code")
                    return (HttpStatusCode.OK, """{"access_token":"graph","expires_in":3600}""");
                LastCode = form;
                return form["code"] == "good" ? (HttpStatusCode.OK, JsonSerializer.Serialize(new { id_token = Token() })) : (HttpStatusCode.BadRequest, "{}");
            }
            if (Down)
                return (HttpStatusCode.Forbidden, "{}");
            if (path.EndsWith("/checkMemberGroups", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(Read(request));
                var asked = body.RootElement.GetProperty("groupIds").EnumerateArray().Select(g => g.GetString()!).ToArray();
                Assert.InRange(asked.Length, 1, 20);
                return asked.Any(Deleted.Contains) ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.OK, JsonSerializer.Serialize(new { value = asked.Where(MemberOf.Contains) }));
            }
            return (HttpStatusCode.OK, JsonSerializer.Serialize(new { id = Person, accountEnabled = Enabled, displayName = "First Person", mail = Address }));
        }

        private string Token() => new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = $"https://login.microsoftonline.com/{Issuer}/v2.0", Audience = Audience,
            NotBefore = (time.GetUtcNow() - Age).UtcDateTime, Expires = (time.GetUtcNow() - Age).AddHours(1).UtcDateTime,
            Claims = new Dictionary<string, object> { ["oid"] = Person, ["tid"] = TenantClaim, ["nonce"] = Nonce },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(WrongKey ? foreign : key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256)
        });

    }

    private static string Read(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
    private static Dictionary<string, string> Form(HttpRequestMessage request) =>
        Read(request).Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDataProtection();
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddScoped<IUserValidator<IdentityUser>, ConsoleUserValidator>();
        collection.AddIdentityCore<IdentityUser>(o => o.User.RequireUniqueEmail = true)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<AcreDb>().AddDefaultTokenProviders().AddClaimsPrincipalFactory<ConsoleClaims>();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddSingleton<IHttpClientFactory>(new Clients(microsoft, provider));
        collection.AddSingleton<SecretBox>();
        collection.AddSingleton<GraphThrottle>();
        collection.AddSingleton<EntraConnector>();
        collection.AddSingleton<IdentityTokens>();
        collection.AddSingleton<EntraSignIn>();
        collection.AddSingleton<OpenIdSignIn>();
        collection.AddSingleton(directory.Trust);
        collection.AddSingleton<LdapSignIn>();
        collection.AddSingleton<PasswordGuard>();
        collection.AddSingleton<WorkerSignal>();
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AdministratorService>();
        collection.AddScoped<SsoService>();
        collection.AddScoped<SsoSettings>();
        services = collection.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var (db, users) = (scope.ServiceProvider.GetRequiredService<AcreDb>(), scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>());
        await db.Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole(nameof(ConsoleRole.Admin)));
        var user = new IdentityUser { UserName = Address, Email = Address };
        Assert.True((await users.CreateAsync(user, "Correct horse 1 battery")).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, nameof(ConsoleRole.Admin))).Succeeded);
        local = user.Id;
        if (!await db.Settings.AnyAsync())
            db.Settings.Add(new Settings { BaseUrl = "https://acre.example.test", FallbackEmail = "fallback@example.test" });
        var entra = new DirectorySource
        {
            Kind = DirectoryKind.Entra, Name = "Tenant", Enabled = true, TenantId = Tenant, ClientId = Client,
            Secret = services.GetRequiredService<SecretBox>().Protect("client-secret")
        };
        db.Sources.Add(entra);
        await db.SaveChangesAsync();
        source = entra.Id;
        var (a, h) = (new DirectoryObject { SourceId = source, ExternalId = Admins, Kind = ObjectKind.Group, Name = "Admins" },
            new DirectoryObject { SourceId = source, ExternalId = Helpers, Kind = ObjectKind.Group, Name = "Helpers" });
        db.Objects.AddRange(a, h);
        await db.SaveChangesAsync();
        (adminGroup, helperGroup) = (a.Id, h.Id);
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync($"s{source}", $"{adminGroup}", ConsoleRole.Admin, local, default));
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync($"s{source}", $"{helperGroup}", ConsoleRole.Maintainer, local, default));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync($"s{source}", true, false, null, local, default));
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
        directory.Dispose();
    }

    private async Task<TResult> RunAsync<TService, TResult>(Func<TService, Task<TResult>> act) where TService : notnull
    {
        await using var scope = services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<bool> RecheckAsync() => RunAsync<SsoService, bool>(async s => { await s.RecheckAsync(default); return true; });

    private async Task<string> SignInAsync(string code = "good", string? nonce = null)
    {
        var ticket = SignInTicket.Create((await RunAsync<SsoService, SignInOption[]>(s => s.OptionsAsync(default))).Single().Id, null);
        microsoft.Nonce = nonce ?? ticket.Nonce;
        var id = await RunAsync<SsoService, string>(async s => (await s.CompleteAsync(ticket, code, "10.0.0.1", default)).User.Id);
        Assert.Equal(ticket.Verifier, microsoft.LastCode["code_verifier"]);
        Assert.Equal("https://acre.example.test/Account/Callback", microsoft.LastCode["redirect_uri"]);
        return id;
    }

    /// <summary>What the next request of this person's session sees.</summary>
    private Task<ClaimsPrincipal> SessionAsync(string id)
    {
        return RunAsync<IServiceProvider, ClaimsPrincipal>(async s => await s.GetRequiredService<IUserClaimsPrincipalFactory<IdentityUser>>()
            .CreateAsync((await s.GetRequiredService<UserManager<IdentityUser>>().FindByIdAsync(id))!));
    }

    private Task<string?> StampAsync(string id) => RunAsync<AcreDb, string?>(db => db.Users.Where(u => u.Id == id).Select(u => u.SecurityStamp).SingleAsync());
    private Task<string[]> OutcomesAsync() => RunAsync<AcreDb, string[]>(db =>
        db.Audit.Where(a => a.Action == AdministratorService.SignIn).OrderBy(a => a.Id).Select(a => a.Outcome).ToArrayAsync());

    [DatabaseFact]
    public async Task The_same_address_as_a_local_account_is_somebody_else()
    {
        microsoft.MemberOf.Add(Helpers);
        var id = await SignInAsync();
        Assert.NotEqual(local, id);
        Assert.Equal(id, await SignInAsync());
        var session = await SessionAsync(id);
        Assert.Equal((ConsoleRole.Maintainer, $"{Address} (Tenant)", "Tenant", true), (session.Role(), session.Identity!.Name, session.Provider(), session.MayEnter()));
        Assert.True(await RunAsync<SsoService, bool>(s => s.IsLocalAsync(Address.ToUpperInvariant())));
        Assert.False(await RunAsync<SsoService, bool>(s => s.IsLocalAsync("other@example.test")));
        // The local account is what an address finds, and the list of users has only local accounts.
        Assert.Equal(local, await RunAsync<UserManager<IdentityUser>, string>(async u => (await u.FindByEmailAsync(Address))!.Id));
        Assert.Equal<IEnumerable<string>>([local], await RunAsync<AdministratorService, string[]>(async a => (await a.ListAsync(default)).Select(r => r.Id).ToArray()));
        await Assert.ThrowsAsync<UserError>(() => RunAsync<AdministratorService, string>(a => a.RemoveAsync(id, local, default)));
        Assert.Null((await SessionAsync(local)).Provider());
    }

    [DatabaseFact]
    public async Task Only_a_selected_group_gives_access_and_a_deleted_one_does_not_hide_the_others()
    {
        Assert.Equal("sso.no-access", (await Assert.ThrowsAsync<UserError>(() => SignInAsync())).Text.Key);
        Assert.Equal(0, await RunAsync<AcreDb, int>(db => db.SsoAccounts.CountAsync()));
        microsoft.MemberOf.UnionWith([Admins, Helpers]);
        Assert.Equal(ConsoleRole.Admin, (await SessionAsync(await SignInAsync())).Role());
        microsoft.Deleted.Add(Admins);
        Assert.Equal(ConsoleRole.Maintainer, (await SessionAsync(await SignInAsync())).Role());
        microsoft.Enabled = false;
        await Assert.ThrowsAsync<UserError>(() => SignInAsync());
        Assert.Equal<IEnumerable<string>>(["no-group", "ok", "ok", "rejected"], await OutcomesAsync());
    }

    [DatabaseFact]
    public async Task A_token_that_fails_any_check_is_refused()
    {
        microsoft.MemberOf.Add(Admins);
        async Task Refused(Action breaks, Action repairs, string? nonce = null, string code = "good")
        {
            breaks();
            Assert.Equal("sso.failed", (await Assert.ThrowsAsync<UserError>(() => SignInAsync(code, nonce))).Text.Key);
            repairs();
        }
        await Refused(() => microsoft.WrongKey = true, () => microsoft.WrongKey = false);
        await Refused(() => microsoft.Audience = Person, () => microsoft.Audience = Client);
        await Refused(() => microsoft.Issuer = Person, () => microsoft.Issuer = Tenant);
        await Refused(() => microsoft.TenantClaim = Person, () => microsoft.TenantClaim = Tenant);
        await Refused(() => microsoft.Age = TimeSpan.FromHours(3), () => microsoft.Age = TimeSpan.Zero);
        await Refused(() => { }, () => { }, nonce: "other");
        Assert.All(await OutcomesAsync(), o => Assert.Equal("sso.token-invalid", o));
        await Refused(() => { }, () => { }, code: "bad");
        Assert.Equal("graph.auth-failed", (await OutcomesAsync())[^1]);
        await SignInAsync();
    }

    [DatabaseFact]
    public async Task Rechecks_change_the_role_and_end_the_session()
    {
        microsoft.MemberOf.Add(Admins);
        var id = await SignInAsync();
        var requests = microsoft.Requests.Count;
        await RecheckAsync();
        Assert.Equal(requests, microsoft.Requests.Count);

        microsoft.MemberOf.Clear();
        microsoft.MemberOf.Add(Helpers);
        clock.Ahead += TimeSpan.FromMinutes(16);
        await RecheckAsync();
        Assert.Equal(ConsoleRole.Maintainer, (await SessionAsync(id)).Role());

        var stamp = await StampAsync(id);
        microsoft.Enabled = false;
        clock.Ahead += TimeSpan.FromMinutes(16);
        await RecheckAsync();
        Assert.Null((await SessionAsync(id)).Role());
        Assert.NotEqual(stamp, await StampAsync(id));
    }

    [DatabaseFact]
    public async Task Without_an_answer_access_lasts_one_hour()
    {
        microsoft.MemberOf.Add(Admins);
        var id = await SignInAsync();
        microsoft.Down = true;
        clock.Ahead += TimeSpan.FromMinutes(50);
        await RecheckAsync();
        Assert.Equal(ConsoleRole.Admin, (await SessionAsync(id)).Role());
        Assert.NotNull((await RunAsync<SsoSettings, IReadOnlyList<SsoProviderRow>>(s => s.ListAsync(default))).Single().Accounts.Single().CheckError);
        clock.Ahead += TimeSpan.FromMinutes(11);
        Assert.False((await SessionAsync(id)).MayEnter());
        // Once it answers again, the open session works again.
        microsoft.Down = false;
        await RecheckAsync();
        Assert.True((await SessionAsync(id)).MayEnter());
    }

    [DatabaseFact]
    public async Task Settings_apply_to_open_sessions_at_once()
    {
        microsoft.MemberOf.UnionWith([Admins, Helpers]);
        var id = await SignInAsync();
        var admins = (await RunAsync<SsoSettings, IReadOnlyList<SsoProviderRow>>(s => s.ListAsync(default))).Single().Groups.Single(g => g.Name == "Admins").Id;
        await RunAsync<SsoSettings, string>(s => s.RemoveGroupAsync(admins, local, default));
        Assert.Equal(ConsoleRole.Maintainer, (await SessionAsync(id)).Role());

        await RunAsync<SsoSettings, bool>(s => s.SaveAsync($"s{source}", true, true, null, local, default));
        Assert.Equal((ConsoleRole.Maintainer, false), ((await SessionAsync(id)).Role(), (await SessionAsync(id)).MayEnter()));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync($"s{source}", true, false, null, local, default));
        Assert.True((await SessionAsync(id)).MayEnter());

        var last = (await RunAsync<SsoSettings, IReadOnlyList<SsoProviderRow>>(s => s.ListAsync(default))).Single().Groups.Single().Id;
        await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoSettings, string>(s => s.RemoveGroupAsync(last, local, default)));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync($"s{source}", false, false, null, local, default));
        Assert.Null((await SessionAsync(id)).Role());
        Assert.Empty(await RunAsync<SsoService, SignInOption[]>(s => s.OptionsAsync(default)));
    }

    [DatabaseFact]
    public async Task An_administrator_from_Entra_cannot_remove_the_last_local_one()
    {
        microsoft.MemberOf.Add(Admins);
        var id = await SignInAsync();
        Assert.Equal("err.admin-last", (await Assert.ThrowsAsync<UserError>(() => RunAsync<AdministratorService, string>(a => a.RemoveAsync(local, id, default)))).Text.Key);
        Assert.Equal("err.admin-last", (await Assert.ThrowsAsync<UserError>(() => RunAsync<AdministratorService, string?>(a => a.ChangeRoleAsync(local, ConsoleRole.Maintainer, id, default)))).Text.Key);
        Assert.Equal(ConsoleRole.Admin, (await SessionAsync(local)).Role());
        // A maintainer from Entra may not manage users at all.
        microsoft.MemberOf.Clear();
        microsoft.MemberOf.Add(Helpers);
        await SignInAsync();
        await Assert.ThrowsAsync<UserError>(() => RunAsync<AdministratorService, AdministratorInvitation>(a => a.InviteAsync("x@example.test", ConsoleRole.Admin, id, default)));
    }

    [DatabaseFact]
    public async Task Resetting_the_second_factor_removes_it_and_ends_the_sessions()
    {
        microsoft.MemberOf.Add(Admins);
        var id = await SignInAsync();
        await RunAsync<UserManager<IdentityUser>, bool>(async u =>
        {
            var user = (await u.FindByIdAsync(id))!;
            return (await u.ResetAuthenticatorKeyAsync(user)).Succeeded && (await u.SetTwoFactorEnabledAsync(user, true)).Succeeded;
        });
        var stamp = await StampAsync(id);
        Assert.Equal($"{Address} (Tenant)", await RunAsync<SsoSettings, string>(s => s.ResetFactorAsync(id, local, default)));
        Assert.NotEqual(stamp, await StampAsync(id));
        Assert.False(await RunAsync<UserManager<IdentityUser>, bool>(async u => (await u.FindByIdAsync(id))!.TwoFactorEnabled));
        await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoSettings, string>(s => s.ResetFactorAsync(local, id, default)));
    }

    private Task<SignInProvider> SaveProviderAsync(SignInKind kind, string? key = null, string authority = OpenIdProvider.Realm, string? secret = "shared-secret-that-is-long-enough", string name = "Company login") =>
        RunAsync<SsoSettings, SignInProvider>(s => s.SaveProviderAsync(key, new ProviderInput(kind, name, authority, "acre", secret, null), local, default));

    private async Task<string> AddProviderAsync(SignInKind kind)
    {
        var key = $"p{(await SaveProviderAsync(kind)).Id}";
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync(key, "/acre/admins", ConsoleRole.Admin, local, default));
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync(key, "/acre/helpers", ConsoleRole.Maintainer, local, default));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync(key, true, false, null, local, default));
        return key;
    }

    private async Task<string> OpenIdSignInAsync(string code = "good", string? nonce = null)
    {
        var ticket = SignInTicket.Create((await RunAsync<SsoService, SignInOption[]>(s => s.OptionsAsync(default))).Single(o => o.Kind != SignInKind.Entra).Id, null);
        provider.Nonce = nonce ?? ticket.Nonce;
        var id = await RunAsync<SsoService, string>(async s => (await s.CompleteAsync(ticket, code, "10.0.0.1", default)).User.Id);
        Assert.Equal(ticket.Verifier, provider.Last["code_verifier"]);
        return id;
    }

    private Task<SsoAccount> AccountAsync(string id) => RunAsync<AcreDb, SsoAccount>(db => db.SsoAccounts.AsNoTracking().SingleAsync(a => a.UserId == id));

    [DatabaseFact]
    public async Task Keycloak_is_asked_again_with_renewed_tokens()
    {
        await AddProviderAsync(SignInKind.Keycloak);
        var url = await RunAsync<SsoService, string>(async s => await s.StartAsync(SignInTicket.Create((await s.OptionsAsync(default)).Single(o => o.Kind == SignInKind.Keycloak).Id, null), Address, null, default));
        Assert.StartsWith(OpenIdProvider.Realm + "/auth?client_id=acre&", url);
        Assert.Contains("scope=openid%20profile%20email&", url);

        provider.Groups = ["/acre/helpers", "/ACRE/ADMINS", "admins"];
        var id = await OpenIdSignInAsync();
        Assert.Equal((ConsoleRole.Maintainer, $"{Address} (Company login)"), ((await SessionAsync(id)).Role(), (await SessionAsync(id)).Identity!.Name));
        Assert.DoesNotContain("refresh-1", (await AccountAsync(id)).RefreshToken);

        // Each refresh token works once, so the second round proves that the new one was kept.
        foreach (var role in new[] { ConsoleRole.Admin, ConsoleRole.Maintainer })
        {
            provider.Groups = role == ConsoleRole.Admin ? ["/acre/helpers", "/acre/admins"] : ["/acre/helpers"];
            clock.Ahead += TimeSpan.FromMinutes(16);
            await RecheckAsync();
            Assert.Equal("refresh_token", provider.Last["grant_type"]);
            Assert.Equal(role, (await SessionAsync(id)).Role());
        }

        var stamp = await StampAsync(id);
        provider.Disabled = true;
        clock.Ahead += TimeSpan.FromMinutes(16);
        await RecheckAsync();
        Assert.Null((await SessionAsync(id)).Role());
        Assert.NotEqual(stamp, await StampAsync(id));
        Assert.Null((await AccountAsync(id)).RefreshToken);
    }

    [DatabaseFact]
    public async Task Authentik_may_keep_groups_out_of_the_token_and_send_an_address_as_the_id()
    {
        provider.Issuer = OpenIdProvider.Realm + "/";
        (provider.Party, provider.ClaimsInToken, provider.Subject, provider.Groups) = (null, false, Address, ["/acre/admins"]);
        await AddProviderAsync(SignInKind.Authentik);
        var url = await RunAsync<SsoService, string>(async s => await s.StartAsync(SignInTicket.Create((await s.OptionsAsync(default)).Single(o => o.Kind == SignInKind.Authentik).Id, null), null, null, default));
        Assert.Contains("offline_access", url);
        var id = await OpenIdSignInAsync();
        Assert.NotEqual(local, id);
        Assert.Equal((ConsoleRole.Admin, "Company login"), ((await SessionAsync(id)).Role(), (await SessionAsync(id)).Provider()));
        // The same address at Microsoft is a third account.
        microsoft.MemberOf.Add(Helpers);
        var ticket = SignInTicket.Create((await RunAsync<SsoService, SignInOption[]>(s => s.OptionsAsync(default))).Single(o => o.Kind == SignInKind.Entra).Id, null);
        microsoft.Nonce = ticket.Nonce;
        Assert.DoesNotContain(await RunAsync<SsoService, string>(async s => (await s.CompleteAsync(ticket, "good", null, default)).User.Id), new[] { local, id });
        clock.Ahead += TimeSpan.FromMinutes(16);
        provider.InfoSubject = "somebody-else";
        await RecheckAsync();
        Assert.Contains("sso.token-invalid", (await AccountAsync(id)).CheckError);
    }

    [DatabaseFact]
    public async Task Without_a_refresh_token_access_ends_after_one_hour()
    {
        (provider.Renews, provider.Groups) = (false, ["/acre/admins"]);
        await AddProviderAsync(SignInKind.Authentik);
        var id = await OpenIdSignInAsync();
        var requests = provider.Requests.Count;
        clock.Ahead += TimeSpan.FromMinutes(59);
        await RecheckAsync();
        Assert.Equal(requests, provider.Requests.Count);
        Assert.True((await SessionAsync(id)).MayEnter());
        clock.Ahead += TimeSpan.FromMinutes(2);
        Assert.False((await SessionAsync(id)).MayEnter());
    }

    [DatabaseFact]
    public async Task An_outage_keeps_the_refresh_token_and_the_session_for_up_to_one_hour()
    {
        provider.Groups = ["/acre/admins"];
        await AddProviderAsync(SignInKind.Keycloak);
        var id = await OpenIdSignInAsync();
        provider.Down = true;
        clock.Ahead += TimeSpan.FromMinutes(30);
        await RecheckAsync();
        Assert.True((await SessionAsync(id)).MayEnter());
        Assert.Contains("app.unreachable", (await AccountAsync(id)).CheckError);
        provider.Down = false;
        clock.Ahead += TimeSpan.FromMinutes(40);
        Assert.False((await SessionAsync(id)).MayEnter());
        await RecheckAsync();
        Assert.True((await SessionAsync(id)).MayEnter());
        // Nothing is asked and kept once every session is over.
        clock.Ahead += TimeSpan.FromHours(9);
        await RecheckAsync();
        Assert.Null((await AccountAsync(id)).RefreshToken);
    }

    [DatabaseFact]
    public async Task Other_providers_tokens_that_fail_a_check_are_refused()
    {
        provider.Groups = ["/acre/admins"];
        var key = await AddProviderAsync(SignInKind.Keycloak);
        async Task Refused(string outcome, Action breaks, Action repairs, string? nonce = null, string code = "good")
        {
            breaks();
            Assert.Equal("sso.failed", (await Assert.ThrowsAsync<UserError>(() => OpenIdSignInAsync(code, nonce))).Text.Key);
            Assert.Equal(outcome, (await OutcomesAsync())[^1]);
            repairs();
        }
        await Refused("sso.token-invalid", () => provider.SharedKey = true, () => provider.SharedKey = false);
        await Refused("sso.token-invalid", () => provider.Party = "other", () => provider.Party = "acre");
        await Refused("sso.token-invalid", () => { }, () => { }, nonce: "other");
        await Refused("sso.code-rejected", () => { }, () => { }, code: "bad");
        await SaveProviderAsync(SignInKind.Keycloak, key, secret: "wrong");
        await Refused("sso.client-rejected", () => { }, () => { });
        await SaveProviderAsync(SignInKind.Keycloak, key);
        provider.Groups = [];
        Assert.Equal("sso.no-access", (await Assert.ThrowsAsync<UserError>(() => OpenIdSignInAsync())).Text.Key);
        provider.Groups = ["/acre/admins"];
        await OpenIdSignInAsync();
    }

    [DatabaseFact]
    public async Task A_provider_is_tied_to_its_address_and_accounts()
    {
        async Task Refused<T>(string error, Func<Task<T>> act) => Assert.Equal(error, (await Assert.ThrowsAsync<UserError>(act)).Text.Key);
        await Refused("err.sso-secret", () => SaveProviderAsync(SignInKind.Keycloak, secret: null));
        await Refused("err.sso-source", () => SaveProviderAsync(SignInKind.Entra));
        await Refused("err.sso-name-used", () => SaveProviderAsync(SignInKind.Keycloak, name: "TENANT"));
        var key = await AddProviderAsync(SignInKind.Keycloak);
        await Refused("err.sso-name-used", () => SaveProviderAsync(SignInKind.Authentik, name: "company LOGIN"));
        // A stored secret stays with its address.
        await Refused("err.sso-secret", () => SaveProviderAsync(SignInKind.Keycloak, key, "https://other.example.test", null));
        await SaveProviderAsync(SignInKind.Keycloak, key, secret: null, name: "Renamed");
        provider.Groups = ["/acre/admins"];
        await OpenIdSignInAsync();
        await Refused("err.sso-issuer-used", () => SaveProviderAsync(SignInKind.Keycloak, key, "https://other.example.test"));
        await Refused("err.sso-provider-used", () => RunAsync<SsoSettings, string>(s => s.RemoveProviderAsync(key, local, default)));
        var unused = $"p{(await SaveProviderAsync(SignInKind.Authentik, authority: "https://unused.example.test")).Id}";
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync(unused, "x", ConsoleRole.Admin, local, default));
        Assert.Equal("Company login", await RunAsync<SsoSettings, string>(s => s.RemoveProviderAsync(unused, local, default)));
        await Refused("err.sso-source", () => RunAsync<SsoSettings, string>(s => s.RemoveProviderAsync($"s{source}", local, default)));

        provider.Issuer = "https://elsewhere.example.test";
        var moved = new SignInProvider { Kind = SignInKind.Keycloak, Authority = OpenIdProvider.Realm + "/sub", ClientId = "acre" };
        Assert.Contains("sso.issuer-differs", (await Assert.ThrowsAsync<DirectoryFailure>(() => services.GetRequiredService<OpenIdSignIn>().TestAsync(moved, default))).Message);
    }

    private const string Kim = "uid=kim,ou=people,dc=example,dc=test", Team = "cn=team,ou=groups,dc=example,dc=test";

    private async Task<long> AddDirectoryAsync()
    {
        FakeDirectory.Entry Group(string name, string id) => new($"cn={name},ou=groups,dc=example,dc=test", ("objectClass", "groupOfNames"), ("cn", name), ("entryUUID", id), ("member", "cn=nobody"));
        directory.Entries.AddRange([new("cn=reader,dc=example,dc=test") { Password = "reader" }, Group("team", Helpers), Group("chiefs", Admins),
            new(Kim, ("objectClass", "person"), ("uid", "kim"), ("mail", Address), ("cn", "Kim B"), ("entryUUID", Person)) { Password = "right" }]);
        directory.Entries[1]["member"] = Kim;
        var input = new ProviderInput(SignInKind.Ldap, "Directory", directory.Address, "cn=reader,dc=example,dc=test", "reader", null, "dc=example,dc=test");
        var id = (await RunAsync<SsoSettings, SignInProvider>(s => s.SaveProviderAsync(null, input, local, default))).Id;
        Assert.Equal("team", await RunAsync<SsoSettings, string>(s => s.SetGroupAsync($"p{id}", Helpers, ConsoleRole.Maintainer, local, default)));
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync($"p{id}", Admins, ConsoleRole.Admin, local, default));
        Assert.Equal("err.sso-group", (await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoSettings, string>(s => s.SetGroupAsync($"p{id}", "team", ConsoleRole.Admin, local, default)))).Text.Key);
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync($"p{id}", true, false, null, local, default));
        // A new server gets the stored password only when it is entered again.
        Assert.Equal("err.sso-bind-secret", (await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoSettings, SignInProvider>(s =>
            s.SaveProviderAsync($"p{id}", input with { Authority = "ldaps://other.example.test", Secret = null }, local, default)))).Text.Key);
        return id;
    }

    private Task<string> DirectorySignInAsync(long id, string name, string password) =>
        RunAsync<SsoService, string>(async s => (await s.SignInAsync(id, name, password, "10.0.0.1", default)).User.Id);

    [DatabaseFact]
    public async Task A_directory_password_signs_in_and_the_reading_account_checks_again()
    {
        var id = await AddDirectoryAsync();
        Assert.Equal("sso.unavailable", (await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoService, string>(s => s.StartAsync(SignInTicket.Create(id, null), null, null, default)))).Text.Key);
        var user = await DirectorySignInAsync(id, "kim", "right");
        Assert.NotEqual(local, user);
        Assert.Equal((ConsoleRole.Maintainer, $"{Address} (Directory)"), ((await SessionAsync(user)).Role(), (await SessionAsync(user)).Identity!.Name));

        // The DN changes with a new name; the account stays the same.
        var (kim, team, chiefs) = (directory.Entries[3], directory.Entries[1], directory.Entries[2]);
        kim.Dn = "uid=kim2,ou=people,dc=example,dc=test";
        kim["uid"] = "kim2";
        team.Dn = "cn=renamed,ou=groups,dc=example,dc=test";
        team["member"] = "cn=nobody";
        chiefs["member"] = kim.Dn;
        directory.Binds.Clear();
        clock.Ahead += TimeSpan.FromMinutes(16);
        await RecheckAsync();
        Assert.Equal(["cn=reader,dc=example,dc=test"], directory.Binds);
        Assert.Equal(ConsoleRole.Admin, (await SessionAsync(user)).Role());
        Assert.Equal(user, await DirectorySignInAsync(id, "kim2", "right"));

        directory.Down = true;
        clock.Ahead += TimeSpan.FromMinutes(30);
        await RecheckAsync();
        Assert.True((await SessionAsync(user)).MayEnter());
        Assert.NotNull((await AccountAsync(user)).CheckError);
        clock.Ahead += TimeSpan.FromMinutes(31);
        Assert.False((await SessionAsync(user)).MayEnter());
        directory.Down = false;
        await RecheckAsync();
        Assert.True((await SessionAsync(user)).MayEnter());

        var stamp = await StampAsync(user);
        directory.Entries.Remove(kim);
        clock.Ahead += TimeSpan.FromMinutes(16);
        await RecheckAsync();
        Assert.False((await SessionAsync(user)).MayEnter());
        Assert.NotEqual(stamp, await StampAsync(user));
    }

    [DatabaseFact]
    public async Task A_rejected_directory_sign_in_says_nothing_about_the_reason()
    {
        var id = await AddDirectoryAsync();
        async Task Rejected(string text, string outcome, string name, string password)
        {
            Assert.Equal(text, (await Assert.ThrowsAsync<UserError>(() => DirectorySignInAsync(id, name, password))).Text.Key);
            Assert.Equal(outcome, (await OutcomesAsync())[^1]);
        }
        await Rejected("account.sign-in-rejected", "rejected", "my-secret-password", "right");
        Assert.Empty(await RunAsync<AcreDb, string[]>(db => db.Audit.Where(a => a.Target.Contains("my-secret")).Select(a => a.Target).ToArrayAsync()));
        for (var i = 0; i < PasswordGuard.Limit; i++)
            await Rejected("account.sign-in-rejected", "rejected", i % 2 == 0 ? "kim" : Address, "wrong");
        // Not even the right one is tried any more, under neither name.
        var binds = directory.Binds.Count(b => b == Kim);
        await Rejected("account.sign-in-rejected", "locked", "KIM", "right");
        Assert.Equal(binds, directory.Binds.Count(b => b == Kim));
        clock.Ahead += PasswordGuard.Window;
        directory.Entries[1]["member"] = "cn=nobody";
        await Rejected("sso.no-access", "no-group", "kim", "right");
        Assert.Equal(0, await RunAsync<AcreDb, int>(db => db.SsoAccounts.CountAsync()));
        directory.Entries[0].Password = "changed";
        await Rejected("sso.failed", "ldap.bind-rejected", "kim", "right");
    }
}
