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
        Assert.Equal(ConsoleRole.Admin, SsoAccess.RoleOf(["a", "B"], groups));
        Assert.Equal(ConsoleRole.Maintainer, SsoAccess.RoleOf(["a", "c"], groups));
        Assert.Null(SsoAccess.RoleOf(["c"], groups));
    }

    [Theory]
    [InlineData("Example.com, @example.org", "example.com,example.org")]
    [InlineData("  ", null)]
    public void Domains_are_normalized(string value, string? expected) => Assert.Equal(expected, SsoSettings.Domains(value));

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
    private ServiceProvider services = null!;
    private long adminGroup, helperGroup, source;
    private string local = "";

    public SingleSignOnTests() => microsoft = new Microsoft(clock);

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

        private static string Read(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        private static Dictionary<string, string> Form(HttpRequestMessage request) =>
            Read(request).Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
    }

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
        collection.AddSingleton<IHttpClientFactory>(microsoft);
        collection.AddSingleton<SecretBox>();
        collection.AddSingleton<GraphThrottle>();
        collection.AddSingleton<EntraConnector>();
        collection.AddSingleton<EntraSignIn>();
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
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync(source, adminGroup, ConsoleRole.Admin, local, default));
        await RunAsync<SsoSettings, string>(s => s.SetGroupAsync(source, helperGroup, ConsoleRole.Maintainer, local, default));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync(source, true, false, null, local, default));
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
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
        Assert.NotNull((await RunAsync<SsoSettings, IReadOnlyList<SsoSourceRow>>(s => s.ListAsync(default))).Single().Accounts.Single().CheckError);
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
        var admins = (await RunAsync<SsoSettings, IReadOnlyList<SsoSourceRow>>(s => s.ListAsync(default))).Single().Groups.Single(g => g.Name == "Admins").Id;
        await RunAsync<SsoSettings, string>(s => s.RemoveGroupAsync(admins, local, default));
        Assert.Equal(ConsoleRole.Maintainer, (await SessionAsync(id)).Role());

        await RunAsync<SsoSettings, bool>(s => s.SaveAsync(source, true, true, null, local, default));
        Assert.Equal((ConsoleRole.Maintainer, false), ((await SessionAsync(id)).Role(), (await SessionAsync(id)).MayEnter()));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync(source, true, false, null, local, default));
        Assert.True((await SessionAsync(id)).MayEnter());

        var last = (await RunAsync<SsoSettings, IReadOnlyList<SsoSourceRow>>(s => s.ListAsync(default))).Single().Groups.Single().Id;
        await Assert.ThrowsAsync<UserError>(() => RunAsync<SsoSettings, string>(s => s.RemoveGroupAsync(last, local, default)));
        await RunAsync<SsoSettings, bool>(s => s.SaveAsync(source, false, false, null, local, default));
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
}
