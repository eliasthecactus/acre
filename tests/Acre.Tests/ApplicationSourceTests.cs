using System.Net;
using System.Text;
using System.Text.Json;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>
/// The Abacus, Secret Server and d.velop connectors against recorded API shapes (from the published OpenAPI documents), and how
/// their accounts and groups relate to the directories.
/// </summary>
public sealed class ApplicationSourceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly SecretBox secrets = new(new EphemeralDataProtectionProvider());
    private bool started;

    // ---------------------------------------------------------------- Abacus

    private static string AbacusUser(int i, params string[] roles) => JsonSerializer.Serialize(new
    {
        userId = Guid(i), name = $"USER{i}", fullName = $"User {i}", mailAddress = $"user{i}@example.test",
        userLogin = new { accountDisabled = i == 2 }, roles, language = "de_CH",
        userClass = new { mainAdministrator = i == 1, administrator = i is 1 or 3, supervisor = false }
    });

    private static string Guid(int i) => $"00000000-0000-0000-0000-{i:D12}";

    private sealed class AbacusApi : FakeApi
    {
        public string TokenEndpoint = "https://abacus.example.test/oauth/oauth2/v1/token";
        public int Users = 150;

        protected override (HttpStatusCode, string) Answer(HttpRequestMessage request, string path, string query)
        {
            switch (path)
            {
                case "/.well-known/openid-configuration":
                    return (HttpStatusCode.OK, JsonSerializer.Serialize(new { token_endpoint = TokenEndpoint }));
                case "/oauth/oauth2/v1/token":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                    Assert.Equal("acre-client:s3cret", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
                    return (HttpStatusCode.OK, """{"access_token":"abacus-token","token_type":"Bearer","expires_in":600}""");
            }
            Assert.Equal("Bearer abacus-token", request.Headers.Authorization?.ToString());
            var page = Query(query, "page_size") is { } size ? int.Parse(size, System.Globalization.CultureInfo.InvariantCulture) : 100;
            var after = Query(query, "last_key");
            return path switch
            {
                "/api/provisioning-users/v1/roles" => (HttpStatusCode.OK, $$$"""
                    [{"roleId":"{{{Guid(901)}}}","name":{"data":{"de":"Buchhaltung","en":"Accounting"}},"menuSet":"FIBU","mandantSet":{"allMandants":false,"mandantRange":"7777,1000-1999"}},
                     {"roleId":"{{{Guid(902)}}}","name":{"data":{"en":"Payroll"}},"mandantSet":{"allMandants":true}}]
                    """),
                "/api/provisioning-users/v1/groups" => (HttpStatusCode.OK, $$$"""
                    [{"groupId":"{{{Guid(801)}}}","name":{"data":{"de":"Finanzen"}},"userIds":["{{{Guid(3)}}}","{{{Guid(4)}}}"],"groupIds":["{{{Guid(802)}}}"],"inactive":false},
                     {"groupId":"{{{Guid(802)}}}","name":{"data":{"de":"Lohn"}},"userIds":["{{{Guid(5)}}}"],"groupIds":[]}]
                    """),
                "/api/provisioning-users/v1/users" => (HttpStatusCode.OK, "[" + string.Join(",",
                    Enumerable.Range(1, Users).Where(i => after is null || i > int.Parse(after[^12..], System.Globalization.CultureInfo.InvariantCulture)).Take(page)
                        .Select(i => AbacusUser(i, i <= 3 ? [Guid(901)] : i == 4 ? [Guid(902), Guid(999)] : []))) + "]"),
                _ => (HttpStatusCode.NotFound, "{}")
            };
        }
    }

    private DirectorySource Abacus(string url = "https://abacus.example.test") => new()
    {
        Id = 7, Kind = DirectoryKind.Abacus, Name = "Abacus", BaseUrl = url, ClientId = "acre-client", Secret = secrets.Protect("s3cret")
    };

    [Fact]
    public async Task Abacus_roles_groups_and_administrator_classes_become_reviewable_groups()
    {
        var api = new AbacusApi();
        var connector = new AbacusConnector(api, secrets, TimeProvider.System, new AppTokens(TimeProvider.System));
        var inventory = await connector.ReadAsync(Abacus(), CancellationToken.None);

        // Users come in two pages of 100, continued with the last ID.
        Assert.Equal(150, inventory.Objects.Values.Count(o => o.Kind == ObjectKind.User));
        Assert.Contains(api.Requests, r => r.Contains("last_key=" + Guid(100), StringComparison.Ordinal));
        var user = inventory.Objects[Guid(2)];
        Assert.Equal(("User 2", "user2@example.test", false, "USER2"), (user.Name, user.Address, user.Enabled, user.Login));

        var accounting = inventory.Objects[AbacusConnector.RoleId(Guid(901))];
        Assert.Equal(("Buchhaltung", Facets.Role), (accounting.Name, accounting.Facet));
        Assert.True(Msg.TryDecode(accounting.Detail, out var scope));
        Assert.Equal("abacus.role-menu-mandants", scope!.Key);
        Assert.Equal(["FIBU", "7777,1000-1999"], scope.Args);
        Assert.Equal([Guid(1), Guid(2), Guid(3)], inventory.Groups[accounting.Id].Members.Order());
        Assert.Equal("Payroll", inventory.Objects[AbacusConnector.RoleId(Guid(902))].Name);
        Assert.Equal([Guid(4)], inventory.Groups[AbacusConnector.RoleId(Guid(902))].Members);
        Assert.False(inventory.Objects.ContainsKey(AbacusConnector.RoleId(Guid(999))));

        var finance = AbacusConnector.GroupId(Guid(801));
        Assert.Equal([Guid(3), Guid(4), AbacusConnector.GroupId(Guid(802))], inventory.Groups[finance].Members.Order());
        Assert.Equal([Guid(5)], inventory.Groups[AbacusConnector.GroupId(Guid(802))].Members);

        Assert.Equal([Guid(1)], inventory.Groups[AbacusConnector.ClassId("mainAdministrator")].Members);
        Assert.Equal([Guid(1), Guid(3)], inventory.Groups[AbacusConnector.ClassId("administrator")].Members.Order());
        Assert.Empty(inventory.Groups[AbacusConnector.ClassId("supervisor")].Members);
        Assert.All(inventory.Groups.Values, g => Assert.Null(g.Error));
        // Read-only: the token request is the only POST.
        Assert.Equal(["POST"], api.Methods.Where(m => m != "GET").Distinct());
    }

    [Fact]
    public async Task Abacus_sends_the_secret_only_to_its_own_host()
    {
        var api = new AbacusApi { TokenEndpoint = "https://login.attacker.test/token" };
        var connector = new AbacusConnector(api, secrets, TimeProvider.System, new AppTokens(TimeProvider.System));
        var error = await Assert.ThrowsAsync<DirectoryFailure>(() => connector.TestAsync(Abacus(), CancellationToken.None));
        Assert.True(Msg.TryDecode(error.Message, out var message));
        Assert.Equal("abacus.token-endpoint", message!.Key);
        Assert.DoesNotContain(api.Requests, r => r.Contains("attacker", StringComparison.Ordinal));

        await Assert.ThrowsAsync<DirectoryFailure>(() => connector.TestAsync(Abacus("http://abacus.example.test"), CancellationToken.None));
    }

    // ---------------------------------------------------------------- Secret Server

    private sealed class DelineaApi : FakeApi
    {
        public bool HrFails;

        protected override (HttpStatusCode, string) Answer(HttpRequestMessage request, string path, string query)
        {
            if (path == "/SecretServer/oauth2/token")
            {
                var form = request.Content!.ReadAsStringAsync().Result;
                Assert.Contains("grant_type=password", form, StringComparison.Ordinal);
                Assert.Contains("username=acre-reader", form, StringComparison.Ordinal);
                Assert.Contains("domain=CORP", form, StringComparison.Ordinal);
                return (HttpStatusCode.OK, """{"access_token":"ss-token","token_type":"bearer","expires_in":"1199"}""");
            }
            Assert.Equal("Bearer ss-token", request.Headers.Authorization?.ToString());
            var skip = int.Parse(Query(query, "skip") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            static string Page(params object[] records) => JsonSerializer.Serialize(new { success = true, records, hasNext = false, total = records.Length });
            return path switch
            {
                "/SecretServer/api/v1/users" => (HttpStatusCode.OK, skip == 0
                    ? JsonSerializer.Serialize(new { success = true, records = new object[] {
                        new { id = 11, userName = "mmuster", displayName = "Max Muster", emailAddress = "max@example.test", enabled = true, domainName = "CORP" },
                        new { id = 12, userName = "local-admin", displayName = "Local Admin", emailAddress = (string?)null, enabled = true, domainName = (string?)null } },
                        hasNext = true, nextSkip = 2 })
                    : Page(new { id = 13, userName = "old", displayName = "Old Account", enabled = false })),
                "/SecretServer/api/v1/groups" => (HttpStatusCode.OK, Page(
                    new { id = 21, name = "Everyone", enabled = true, synchronized = false },
                    new { id = 22, name = "IT-Admins", enabled = true, synchronized = true, domainName = "CORP" })),
                "/SecretServer/api/v1/groups/22" => (HttpStatusCode.OK, """{"id":22,"name":"IT-Admins","enabled":true,"synchronized":true,"adGuid":"5B6D2F43-0000-0000-0000-000000000022"}"""),
                "/SecretServer/api/v1/groups/21/users" => (HttpStatusCode.OK, Page(new { userId = 11 }, new { userId = 12 }, new { userId = 13 })),
                "/SecretServer/api/v1/groups/22/users" => (HttpStatusCode.OK, Page(new { userId = 11 })),
                "/SecretServer/api/v1/groups/31/users" => (HttpStatusCode.OK, Page(new { userId = 12, userName = "local-admin" })),
                "/SecretServer/api/v1/groups/41/users" => (HttpStatusCode.OK, Page(new { userId = 13 })),
                "/SecretServer/api/v1/roles" => (HttpStatusCode.OK, Page(new { id = 1, name = "Administrator", enabled = true })),
                "/SecretServer/api/v1/roles/1/groups" => (HttpStatusCode.OK, Page(
                    new { groupId = 22, name = "IT-Admins", personal = false }, new { groupId = 31, name = "local-admin", personal = true })),
                "/SecretServer/api/v1/folders" => (HttpStatusCode.OK, Page(
                    new { id = 100, folderName = "IT", folderPath = "\\IT", parentFolderId = -1, inheritPermissions = false },
                    new { id = 101, folderName = "Server", folderPath = "\\IT\\Server", parentFolderId = 100, inheritPermissions = true },
                    new { id = 102, folderName = "Network", folderPath = "\\IT\\Server\\Network", parentFolderId = 101, inheritPermissions = true },
                    new { id = 103, folderName = "HR", folderPath = "\\IT\\HR", parentFolderId = 100, inheritPermissions = false })),
                "/SecretServer/api/v1/folder-permissions" => Query(query, "filter.folderId") switch
                {
                    "100" => (HttpStatusCode.OK, Page(
                        new { folderId = 100, groupId = 22, groupName = "IT-Admins", folderAccessRoleId = 1, folderAccessRoleName = "Owner", secretAccessRoleId = 1, secretAccessRoleName = "Owner" },
                        new { folderId = 100, groupId = 21, groupName = "Everyone", folderAccessRoleId = 4, folderAccessRoleName = "View", secretAccessRoleId = 5, secretAccessRoleName = "List" })),
                    "103" when HrFails => (HttpStatusCode.Forbidden, "{}"),
                    "103" => (HttpStatusCode.OK, Page(
                        new { folderId = 103, userId = 11, userName = "mmuster", folderAccessRoleId = 2, folderAccessRoleName = "Edit", secretAccessRoleId = 2, secretAccessRoleName = "Edit" },
                        new { folderId = 103, groupId = 41, groupName = "HR team (hidden)", folderAccessRoleId = 2, folderAccessRoleName = "Edit", secretAccessRoleId = 2, secretAccessRoleName = "Edit" })),
                    _ => (HttpStatusCode.Forbidden, "{}")
                },
                "/SecretServer/api/v2/secrets" => (HttpStatusCode.OK, Page(
                    new { id = 500, name = "domain admin", folderId = 101, inheritsPermissions = false },
                    new { id = 501, name = "switch", folderId = 102, inheritsPermissions = true })),
                "/SecretServer/api/v1/secret-permissions" => (HttpStatusCode.OK, Page(
                    new { secretId = 500, userId = 12, userName = "local-admin", secretAccessRoleId = 1, secretAccessRoleName = "Owner" })),
                _ => (HttpStatusCode.NotFound, "{}")
            };
        }
    }

    [Fact]
    public async Task Secret_Server_groups_roles_and_permissions_become_reviewable_groups()
    {
        var api = new DelineaApi();
        var connector = new DelineaConnector(api, secrets, TimeProvider.System, new AppTokens(TimeProvider.System));
        var source = new DirectorySource
        {
            Id = 8, Kind = DirectoryKind.Delinea, Name = "Vault", BaseUrl = "https://vault.example.test/SecretServer",
            BindName = "CORP\\acre-reader", Secret = secrets.Protect("pa55")
        };
        var inventory = await connector.ReadAsync(source, CancellationToken.None);

        Assert.Equal(["11", "12", "13"], inventory.Objects.Values.Where(o => o.Kind == ObjectKind.User).Select(o => o.Id).Order());
        Assert.Equal(("Max Muster", "mmuster", true), (inventory.Objects["11"].Name, inventory.Objects["11"].Login, inventory.Objects["11"].Enabled));
        Assert.Contains(api.Requests, r => r.Contains("/users?filter.includeInactive=true&skip=2", StringComparison.Ordinal));

        // The synchronized AD group carries the AD object GUID; the personal group is replaced by its user.
        Assert.Equal("5B6D2F43-0000-0000-0000-000000000022", inventory.Objects["group:22"].CopyOf);
        Assert.Equal(["12", "group:22"], inventory.Groups["role:1"].Members.Order());
        Assert.False(inventory.Objects.ContainsKey("group:31"));

        // One group per folder that sets its own permissions and per pair of folder and secret role.
        var owners = inventory.Objects[DelineaConnector.FolderId("100", "1", "1")];
        Assert.Equal(("\\IT (Folder: Owner, Secrets: Owner)", Facets.Folder), (owners.Name, owners.Facet));
        Assert.True(Msg.TryDecode(owners.Detail, out var heirs));
        Assert.Equal(("delinea.folder-heirs", 2L), (heirs!.Key, Convert.ToInt64(heirs.Args[0], System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(["group:22"], inventory.Groups[owners.Id].Members);
        Assert.Equal(["group:21"], inventory.Groups[DelineaConnector.FolderId("100", "4", "5")].Members);
        Assert.Equal(["11", "group:41"], inventory.Groups[DelineaConnector.FolderId("103", "2", "2")].Members.Order());
        Assert.DoesNotContain(inventory.Objects.Keys, k => k.StartsWith("folder:101", StringComparison.Ordinal));
        // A group seen only in a permission is read like the others.
        Assert.Equal(["13"], inventory.Groups["group:41"].Members);
        Assert.Equal(["11", "12", "13"], inventory.Groups["group:21"].Members.Order());

        var secret = inventory.Objects[DelineaConnector.SecretId("500", "1")];
        Assert.Equal(("\\IT\\Server\\domain admin (Owner)", Facets.Secret), (secret.Name, secret.Facet));
        Assert.Equal(["12"], inventory.Groups[secret.Id].Members);
        Assert.DoesNotContain(api.Requests, r => r.Contains("filter.secretId=501", StringComparison.Ordinal));
        Assert.All(inventory.Groups.Values, g => Assert.Null(g.Error));
        Assert.Equal(["POST"], api.Methods.Where(m => m != "GET").Distinct());
        Assert.Empty(inventory.Unread);

        // One folder's permissions fail: a blocked placeholder, and the folder's scope is unread so that its known
        // role groups are kept rather than removed. Other folders are read as before.
        inventory = await new DelineaConnector(new DelineaApi { HrFails = true }, secrets, TimeProvider.System, new AppTokens(TimeProvider.System))
            .ReadAsync(source, CancellationToken.None);
        Assert.Equal(["folder:103:"], inventory.Unread.Keys);
        Assert.NotNull(inventory.Groups[DelineaConnector.FolderId("103", "?", "?")].Error);
        Assert.NotNull(inventory.UnreadError(DelineaConnector.FolderId("103", "2", "2")));
        Assert.Null(inventory.UnreadError(DelineaConnector.FolderId("100", "1", "1")));
        Assert.Equal(["group:22"], inventory.Groups[owners.Id].Members);
    }

    // ---------------------------------------------------------------- d.velop

    private const string AdGroupGuid = "5b6d2f43-0000-0000-0000-000000000022";

    private sealed class DVelopApi : FakeApi
    {
        public bool Cloud;
        public HttpStatusCode? ConfigStatus;
        public bool PermissionsMissing;

        protected override (HttpStatusCode, string) Answer(HttpRequestMessage request, string path, string query)
        {
            Assert.Equal("Bearer api-key", request.Headers.Authorization?.ToString());
            Assert.Equal("https://dms.example.test", request.Headers.GetValues("Origin").Single());
            var start = int.Parse(Query(query, "startIndex") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            // The server sends at most two entries per page, whatever count asks for.
            static string Page(string key, int start, params object[] all) => JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["totalResults"] = all.Length, ["startIndex"] = start, [key] = all.Skip(start - 1).Take(2).ToArray()
            });
            return path switch
            {
                "/identityprovider/validate" => (HttpStatusCode.OK, """{"id":"u9","userName":"acre-reader"}"""),
                "/identityprovider/scim/users" => (HttpStatusCode.OK, Page("resources", start,
                    new { id = "u1", userName = "mmuster", displayName = "Max Muster", emails = new object[] { new { value = "old@example.test" }, new { value = "max@example.test", primary = true } },
                        groups = new object[] { new { value = AdGroupGuid } } },
                    new { id = "u2", userName = "CORP\\pfrei", name = new { givenName = "Petra", familyName = "Frei" }, preferredLanguage = "de-CH",
                        groups = new object[] { new { value = "loc" } } },
                    new { id = "u3", userName = "admin", displayName = "Admin", groups = Array.Empty<object>() })),
                "/identityprovider/scim/groups" => (HttpStatusCode.OK, Page("Resources", start,
                    new { id = AdGroupGuid.ToUpperInvariant(), displayName = "IT-Admins", members = new object[] { new { value = "u1", type = "user" } } },
                    new { id = "loc", displayName = "Rechnungsfreigabe" })),
                "/identityprovider/scim/groups/loc" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    id = "loc", displayName = "Rechnungsfreigabe",
                    members = new object[] { new { value = "u2" }, new { value = AdGroupGuid.ToUpperInvariant(), type = "group" } }
                })),
                "/identityprovider/scim/groups/dc4885ef-a72c-4489-95a1-f37269d6e48d" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    id = "DC4885EF-A72C-4489-95A1-F37269D6E48D", displayName = "Administrators", members = new object[] { new { value = "u3", type = "user" } }
                })),
                "/dmsconfig/r" when ConfigStatus is { } status => (status, "{}"),
                "/dmsconfig/r/R1/permissions" when PermissionsMissing => (HttpStatusCode.NotFound, "{}"),
                "/dmsconfig/r" when Cloud => (HttpStatusCode.OK, """{"_embedded":{"repositories":[{"id":"R1","name":"Archiv"}]}}"""),
                "/dmsconfig/r/R1/permissions" when Cloud => (HttpStatusCode.OK, $$$"""
                    {"_embedded":{"permissions":[{"id":"p1","name":"Kreditoren","restrictions":[{"key":"CATEGORY","value":"invoice"}],
                      "assignments":[
                        {"subject":"loc","type":"GROUP","read":"ALLOWED","write":"ALLOWED","delete":"DENIED"},
                        {"subject":"{{{AdGroupGuid}}}","type":"GROUP","read":"INHERITED","write":"DENIED","delete":"DENIED"},
                        {"subject":"app-x","type":"APP","read":"ALLOWED","write":"ALLOWED","delete":"ALLOWED"},
                        {"subject":"nobody","type":"GROUP","read":"DENIED","write":"DENIED","delete":"DENIED"}]}]}}
                    """),
                _ => (HttpStatusCode.NotFound, "{}")
            };
        }
    }

    [Fact]
    public async Task DVelop_groups_and_administrators_become_reviewable_groups_and_cloud_permissions_are_read()
    {
        var source = new DirectorySource
        {
            Id = 9, Kind = DirectoryKind.DVelop, Name = "DMS", BaseUrl = "https://dms.example.test", Secret = secrets.Protect("api-key")
        };
        var onPremises = new DVelopApi();
        var connector = new DVelopConnector(onPremises, secrets, TimeProvider.System);
        await connector.TestAsync(source, CancellationToken.None);
        var inventory = await connector.ReadAsync(source, CancellationToken.None);

        // Pages follow totalResults even when the server returns fewer entries than asked for.
        Assert.Equal(["u1", "u2", "u3"], inventory.Objects.Values.Where(o => o.Kind == ObjectKind.User).Select(o => o.Id).Order());
        Assert.Contains(onPremises.Requests, r => r.EndsWith("/scim/users?startIndex=3&count=500", StringComparison.Ordinal));
        var max = inventory.Objects["u1"];
        Assert.Equal(("Max Muster", "max@example.test", "mmuster", (bool?)null), (max.Name, max.Address, max.Login, max.Enabled));
        Assert.Equal(("Petra Frei", "CORP\\pfrei"), (inventory.Objects["u2"].Name, inventory.Objects["u2"].Login));

        // A group read from AD keeps its GUID for the link to the AD group; a d.velop group's members are read on their own.
        var adCopy = inventory.Objects[DVelopConnector.GroupId(AdGroupGuid.ToUpperInvariant())];
        Assert.Equal((AdGroupGuid.ToUpperInvariant(), Facets.Group), (adCopy.CopyOf, adCopy.Facet));
        Assert.Equal(["u1"], inventory.Groups[adCopy.Id].Members);
        Assert.Equal(["group:" + AdGroupGuid.ToUpperInvariant(), "u2"], inventory.Groups["group:loc"].Members.Order(StringComparer.Ordinal));

        // The administrator group is read even though the list leaves it out, and is never linked to AD.
        var admins = inventory.Objects["group:DC4885EF-A72C-4489-95A1-F37269D6E48D"];
        Assert.Equal(("Administrators (d.velop)", Facets.Role, (string?)null), (admins.Name, admins.Facet, admins.CopyOf));
        Assert.True(Msg.TryDecode(admins.Detail, out var scope));
        Assert.Equal("dvelop.admins", scope!.Key);
        Assert.Equal(["u3"], inventory.Groups[admins.Id].Members);

        // On premises there is no DmsConfig: nothing is missing, nothing fails.
        Assert.DoesNotContain(inventory.Objects.Keys, k => k.StartsWith("permission:", StringComparison.Ordinal));
        Assert.All(inventory.Groups.Values, g => Assert.Null(g.Error));
        Assert.Empty(inventory.Unread);
        Assert.Equal(["GET"], onPremises.Methods.Distinct());

        // A key that may no longer read DmsConfig, or a repository whose permissions do not load, is not every
        // permission gone: those scopes are reported as unread, so their groups stay blocked rather than removed.
        inventory = await new DVelopConnector(new DVelopApi { Cloud = true, ConfigStatus = HttpStatusCode.Forbidden }, secrets, TimeProvider.System)
            .ReadAsync(source, CancellationToken.None);
        Assert.Equal(["permission:"], inventory.Unread.Keys);
        Assert.NotNull(inventory.UnreadError(DVelopConnector.PermissionId("R1", "p1", "rw")));
        Assert.Null(inventory.UnreadError("group:loc"));
        inventory = await new DVelopConnector(new DVelopApi { Cloud = true, PermissionsMissing = true }, secrets, TimeProvider.System)
            .ReadAsync(source, CancellationToken.None);
        Assert.Equal(["permission:R1:"], inventory.Unread.Keys);

        var cloud = new DVelopApi { Cloud = true };
        inventory = await new DVelopConnector(cloud, secrets, TimeProvider.System).ReadAsync(source, CancellationToken.None);
        var write = inventory.Objects[DVelopConnector.PermissionId("R1", "p1", "rw")];
        Assert.Equal(("Archiv: Kreditoren (Read, Write)", Facets.Permission), (write.Name, write.Facet));
        Assert.True(Msg.TryDecode(write.Detail, out var limit));
        Assert.Equal(("dvelop.permission-scope", "CATEGORY = invoice"), (limit!.Key, limit.Args[0]));
        Assert.Equal(["group:loc"], inventory.Groups[write.Id].Members);
        Assert.Equal(["group:" + AdGroupGuid], inventory.Groups[DVelopConnector.PermissionId("R1", "p1", "r")].Members);
        // Apps are part of d.velop, and an assignment that grants nothing is no access.
        Assert.False(inventory.Objects.ContainsKey(DVelopConnector.PermissionId("R1", "p1", "rwd")));
        Assert.Equal(["GET"], cloud.Methods.Distinct());
    }

    // ---------------------------------------------------------------- Directory relations

    [DatabaseFact]
    public async Task Application_accounts_are_matched_to_directory_users_and_synced_groups_to_their_AD_group()
    {
        await postgres.StartAsync();
        started = true;
        await using var db = new AcreDb(new DbContextOptionsBuilder<AcreDb>().UseNpgsql(postgres.GetConnectionString()).Options);
        await db.Database.MigrateAsync();
        var ad = new DirectorySource { Kind = DirectoryKind.AdDs, Name = "corp" };
        var entra = new DirectorySource { Kind = DirectoryKind.Entra, Name = "tenant" };
        var vault = new DirectorySource { Kind = DirectoryKind.Delinea, Name = "vault" };
        var dms = new DirectorySource { Kind = DirectoryKind.DVelop, Name = "dms" };
        db.Sources.AddRange(ad, entra, vault, dms);
        await db.SaveChangesAsync();
        DirectoryObject User(DirectorySource source, string id, string name, string? mail, string? login, bool enabled = true) => new()
        {
            SourceId = source.Id, ExternalId = id, Kind = ObjectKind.User, Name = name, Address = mail, Login = login, Enabled = enabled
        };
        var adMax = User(ad, "a1", "Max Muster", "Max@Example.test", "mmuster");
        var adOld = User(ad, "a2", "Old Account", null, "old", enabled: false);
        var entraMax = User(entra, "e1", "Max Muster", "max@example.test", "max@example.test");
        var entraOnly = User(entra, "e2", "Cloud Only", null, "cloud@example.test");
        var vaultMax = User(vault, "11", "Max", "max@example.test", "mmuster");
        var vaultOld = User(vault, "13", "Old", null, "CORP\\old");
        var vaultCloud = User(vault, "14", "Cloud", null, "cloud@example.test");
        var vaultLocal = User(vault, "12", "Local Admin", null, "local-admin");
        var adGroup = new DirectoryObject { SourceId = ad.Id, ExternalId = "5b6d2f43-0000-0000-0000-000000000022", Kind = ObjectKind.Group, Name = "IT-Admins" };
        var vaultGroup = new DirectoryObject { SourceId = vault.Id, ExternalId = "group:22", Kind = ObjectKind.Group, Name = "IT-Admins", CopyOf = "5b6d2f43-0000-0000-0000-000000000022" };
        var dmsGroup = new DirectoryObject { SourceId = dms.Id, ExternalId = "group:" + AdGroupGuid.ToUpperInvariant(), Kind = ObjectKind.Group, Name = "IT-Admins", CopyOf = AdGroupGuid };
        var dmsLocal = new DirectoryObject { SourceId = dms.Id, ExternalId = "group:loc", Kind = ObjectKind.Group, Name = "Rechnungsfreigabe" };
        db.Objects.AddRange(adMax, adOld, entraMax, entraOnly, vaultMax, vaultOld, vaultCloud, vaultLocal, adGroup, vaultGroup, dmsGroup, dmsLocal);
        await db.SaveChangesAsync();

        var people = await PersonMatch.FindAsync(db, new[] { vaultMax, vaultOld, vaultCloud, vaultLocal }
            .Select(o => new PersonMatch.Account(o.Id, o.Address, o.Login)).ToArray(), CancellationToken.None);
        // Mail first and AD before Entra; then the sign-in name without the domain; an account nobody owns stays unmatched.
        Assert.Equal(adMax.Id, people[vaultMax.Id]!.Id);
        Assert.Equal((adOld.Id, false), (people[vaultOld.Id]!.Id, people[vaultOld.Id]!.Enabled));
        Assert.Equal(entraOnly.Id, people[vaultCloud.Id]!.Id);
        Assert.Null(people[vaultLocal.Id]);

        // The review snapshot of a folder permission shows each account with its directory account, or flags it.
        var now = DateTimeOffset.UtcNow;
        vault.LastSuccessAt = now;
        var folder = new DirectoryObject { SourceId = vault.Id, ExternalId = "folder:100:1:1", Kind = ObjectKind.Group, Name = "\\IT", Facet = Facets.Folder,
            CoverageComplete = true, MembershipAt = now };
        db.Objects.Add(folder);
        await db.SaveChangesAsync();
        db.Edges.AddRange(new MembershipEdge { GroupId = folder.Id, MemberId = vaultOld.Id }, new MembershipEdge { GroupId = folder.Id, MemberId = vaultLocal.Id });
        await db.SaveChangesAsync();
        var (graph, blocker) = await Acre.Reviews.SnapshotCapture.ReadAsync(db, folder.Id, now, 24, CancellationToken.None);
        Assert.Null(blocker);
        var shown = graph!.Data.Direct.ToDictionary(m => m.Id);
        Assert.True(shown[vaultOld.Id].Matched);
        Assert.Equal(new Acre.Reviews.SnapshotPerson("Old Account", "corp", false), shown[vaultOld.Id].Person);
        Assert.True(shown[vaultLocal.Id].Matched);
        Assert.Null(shown[vaultLocal.Id].Person);

        var links = await GroupLinks.Query(db).OrderBy(l => l.CopyId).Select(l => new { l.CopyId, l.OriginalId }).ToListAsync();
        // The Secret Server and d.velop copies of the AD group are covered by its review; the d.velop group of its own is not.
        Assert.Equal([new { CopyId = vaultGroup.Id, OriginalId = adGroup.Id }, new { CopyId = dmsGroup.Id, OriginalId = adGroup.Id }], links);
        Assert.True(await db.Objects.AnyAsync(o => o.Id == vaultGroup.Id && GroupLinks.Query(db).Any(l => l.CopyId == o.Id)));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (started)
            await postgres.DisposeAsync();
    }
}

/// <summary>An HTTP client factory whose client answers from <see cref="Answer"/> and records every request.</summary>
internal abstract class FakeApi : HttpMessageHandler, IHttpClientFactory
{
    public List<string> Requests { get; } = [];
    public List<string> Methods { get; } = [];

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected abstract (HttpStatusCode Status, string Body) Answer(HttpRequestMessage request, string path, string query);

    protected static string? Query(string query, string name) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .Where(p => Uri.UnescapeDataString(p[0]) == name).Select(p => Uri.UnescapeDataString(p.ElementAtOrDefault(1) ?? "")).FirstOrDefault();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            Methods.Add(request.Method.Method);
        }
        var (status, body) = Answer(request, request.RequestUri!.AbsolutePath, request.RequestUri.Query);
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
