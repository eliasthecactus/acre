using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;

namespace Acre.Directory;

/// <summary>
/// d.velop documents (d.3) through the identity provider's SCIM interface (/identityprovider/scim), signed in with the
/// API key of a technical user. Groups and their members become reviewable groups, the built-in administrator group
/// marked as a role. Groups the identity provider reads from Active Directory keep their object GUID as ID and are
/// linked to that AD group. In the d.velop cloud, the repository permissions of DmsConfig are read too when the key
/// may see them; on premises that interface does not exist and is skipped. Read-only: only GET requests.
/// </summary>
internal sealed class DVelopConnector(IHttpClientFactory clients, SecretBox secrets, TimeProvider clock) : IDirectoryConnector
{
    private const string Scim = "identityprovider/scim/";
    internal const int PageSize = 500;
    /// <summary>Users with administrative rights in d.velop (identity provider).</summary>
    internal const string AdminGroup = "dc4885ef-a72c-4489-95a1-f37269d6e48d";
    /// <summary>Tenant administrators in the d.velop cloud.</summary>
    internal const string TenantAdminGroup = "6db690cb-ea1b-4d45-b00b-63a2e7b21816";

    public DirectoryKind Kind => DirectoryKind.DVelop;

    public async Task TestAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = Connect(client, source);
        var (self, _) = await session.GetAsync("identityprovider/validate", ct);
        self!.Dispose();
        foreach (var path in new[] { "users", "groups" })
        {
            var (document, _) = await session.GetAsync($"{Scim}{path}?startIndex=1&count=1", ct);
            using (document)
                _ = Resources(document!.RootElement).Count();
        }
    }

    public async Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = Connect(client, source);
        var inventory = new DirectoryInventory();
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Memberships as each user lists them: a second view that fills groups whose list entry omits members.
        var listed = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        await foreach (var user in ListAsync(session, "users", ct))
        {
            var id = Id(user);
            users.Add(id);
            var login = AppApi.Text(AppApi.String(user, "userName"), 256);
            inventory.Observe(new(id, ObjectKind.User, AppApi.Text(AppApi.String(user, "displayName")) ?? Name(user) ?? login ?? id,
                DirectoryAddress.Parse(Mail(user)), Enabled(user), HasMetadata: true,
                Language: AppApi.String(user, "preferredLanguage") ?? AppApi.String(user, "locale"), Login: login));
            foreach (var group in Values(user, "groups"))
                (listed.TryGetValue(group, out var members) ? members : listed[group] = new(StringComparer.OrdinalIgnoreCase)).Add(id);
        }

        var groups = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var group in ListAsync(session, "groups", ct))
        {
            seen.Add(Id(group));
            groups.Add(group);
        }
        // The administrator group is not always part of the list; it is the one group every review should cover.
        if (!seen.Contains(AdminGroup))
        {
            var (admins, _) = await session.GetAsync($"{Scim}groups/{AdminGroup}", ct, allowMissing: true);
            if (admins is not null)
            {
                groups.Add(admins.RootElement.Clone());
                admins.Dispose();
            }
        }

        foreach (var group in groups)
        {
            var raw = Id(group);
            var id = GroupId(raw);
            var admin = raw.Equals(AdminGroup, StringComparison.OrdinalIgnoreCase) || raw.Equals(TenantAdminGroup, StringComparison.OrdinalIgnoreCase);
            var name = AppApi.Text(AppApi.String(group, "displayName")) ?? id;
            inventory.Observe(new(id, ObjectKind.Group, admin ? $"{name} (d.velop)" : name, HasMetadata: true,
                Facet: admin ? Facets.Role : Facets.Group,
                Detail: admin ? new Msg(raw.Equals(AdminGroup, StringComparison.OrdinalIgnoreCase) ? "dvelop.admins" : "dvelop.tenant-admins").Encode() : null,
                // A group read from Active Directory keeps its object GUID; a d.velop group's GUID matches no AD group.
                CopyOf: admin ? null : raw));
            var membership = new GroupMembership();
            inventory.Groups[id] = membership;
            JsonElement? members = group.TryGetProperty("members", out var list) && list.ValueKind == JsonValueKind.Array ? list : null;
            if (members is null)
            {
                // The list left the members out: read this group on its own. Users only name the groups they are in
                // themselves, so their lists alone would miss nested groups.
                var (single, _) = await session.GetAsync($"{Scim}groups/{Uri.EscapeDataString(raw)}", ct, allowMissing: true);
                using (single)
                    if (single is not null && single.RootElement.TryGetProperty("members", out var full) && full.ValueKind == JsonValueKind.Array)
                        foreach (var member in full.EnumerateArray())
                            AddMember(inventory, membership, users, member);
            }
            else if (members is { } array)
                foreach (var member in array.EnumerateArray())
                    AddMember(inventory, membership, users, member);
            if (listed.TryGetValue(raw, out var byUser))
                membership.Members.UnionWith(byUser);
        }

        await ReadPermissionsAsync(session, inventory, users, ct);
        inventory.EnumeratedKinds.UnionWith([ObjectKind.Group, ObjectKind.User]);
        return inventory;
    }

    public async Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
    {
        if (externalId.Contains(':', StringComparison.Ordinal)) return new(OwnerStatus.Unverified);
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = Connect(client, source);
        var (document, _) = await session.GetAsync($"{Scim}users/{Uri.EscapeDataString(externalId)}", ct, allowMissing: true);
        using (document)
            return document is null ? new(OwnerStatus.Missing) : DirectoryAddress.Owner(Enabled(document.RootElement), Mail(document.RootElement));
    }

    internal static string GroupId(string id) => $"group:{id}";
    internal static string PermissionId(string repository, string permission, string rights) => $"permission:{repository}:{permission}:{rights}";

    private AppSession Connect(HttpClient client, DirectorySource source)
    {
        var root = AppApi.BaseUri(source);
        var key = AppApi.OpenSecret(secrets, source.Secret) ?? throw new DirectoryFailure("app.no-credential");
        // The API key is the bearer token itself. DmsConfig refuses requests without the caller's origin.
        var origin = root.GetLeftPart(UriPartial.Authority);
        return new AppSession(client, root, (_, _) => Task.FromResult(key), clock, headers => headers.TryAddWithoutValidation("Origin", origin));
    }

    /// <summary>
    /// The repository permissions of the d.velop cloud (DmsConfig): one group per permission and combination of rights,
    /// with the groups it is assigned to. Skipped where the interface does not exist (on premises) or the key may not
    /// read it (no tenant administrator).
    /// </summary>
    private static async Task ReadPermissionsAsync(AppSession session, DirectoryInventory inventory, HashSet<string> users, CancellationToken ct)
    {
        JsonDocument? repositories;
        try { (repositories, _) = await session.GetAsync("dmsconfig/r", ct, allowMissing: true); }
        catch (DirectoryFailure error) when (Is(error, "app.forbidden") || Is(error, "app.unauthorized"))
        {
            // A key that never could read DmsConfig has no permission groups to keep; one that could has lost the right,
            // which is not the same as every permission being gone.
            inventory.MarkUnread("permission:", Msg.TryDecode(error.Message, out var message) ? message! : new Msg("app.forbidden"));
            return;
        }
        if (repositories is null) return;
        var list = new List<(string Id, string Name)>();
        using (repositories)
            foreach (var repository in Embedded(repositories.RootElement, "repositories"))
                if (AppApi.String(repository, "id") is { Length: > 0 } id)
                    list.Add((id, AppApi.Text(AppApi.String(repository, "name")) ?? id));

        // DmsConfig takes one request at a time.
        foreach (var (repository, repositoryName) in list)
        {
            var (document, _) = await session.GetAsync($"dmsconfig/r/{Uri.EscapeDataString(repository)}/permissions", ct, allowMissing: true);
            if (document is null)
            {
                inventory.MarkUnread($"permission:{repository}:", new Msg("dvelop.permissions-unread", repositoryName));
                continue;
            }
            using (document)
                foreach (var permission in Embedded(document.RootElement, "permissions"))
                {
                    if (AppApi.String(permission, "id") is not { Length: > 0 } permissionId) continue;
                    var name = AppApi.Text(AppApi.String(permission, "name")) ?? permissionId;
                    var scope = Restrictions(permission);
                    if (!permission.TryGetProperty("assignments", out var assignments) || assignments.ValueKind != JsonValueKind.Array) continue;
                    // An app (type APP) is part of d.velop itself, not a person whose access is reviewed.
                    var people = assignments.EnumerateArray()
                        .Where(a => !string.Equals(AppApi.String(a, "type"), "APP", StringComparison.OrdinalIgnoreCase));
                    foreach (var grant in people.GroupBy(Rights).Where(g => g.Key.Length > 0))
                    {
                        var id = PermissionId(repository, permissionId, grant.Key);
                        inventory.Observe(new(id, ObjectKind.Group, $"{repositoryName}: {name} ({RightsName(grant.Key)})", HasMetadata: true,
                            Facet: Facets.Permission, Detail: scope is null ? null : new Msg("dvelop.permission-scope", scope).Encode()));
                        var membership = new GroupMembership();
                        inventory.Groups[id] = membership;
                        foreach (var assignment in grant)
                        {
                            var subject = AppApi.String(assignment, "subject");
                            var type = AppApi.String(assignment, "type");
                            if (string.IsNullOrEmpty(subject)) membership.Incomplete("dvelop.grant-unknown");
                            else if (string.Equals(type, "GROUP", StringComparison.OrdinalIgnoreCase))
                            {
                                membership.Members.Add(GroupId(subject));
                                inventory.Observe(new(GroupId(subject), ObjectKind.Group, null, Facet: Facets.Group));
                            }
                            else if (string.Equals(type, "USER", StringComparison.OrdinalIgnoreCase) || users.Contains(subject))
                            {
                                membership.Members.Add(subject);
                                inventory.Observe(new(subject, ObjectKind.User, null));
                            }
                            else membership.Incomplete("dvelop.grant-unknown");
                        }
                    }
                }
        }
    }

    private static void AddMember(DirectoryInventory inventory, GroupMembership membership, HashSet<string> users, JsonElement member)
    {
        var value = member.ValueKind == JsonValueKind.String ? member.GetString() : AppApi.String(member, "value");
        if (string.IsNullOrWhiteSpace(value))
        {
            membership.Incomplete("dvelop.member-unknown");
            return;
        }
        var type = AppApi.String(member, "type");
        if (string.Equals(type, "group", StringComparison.OrdinalIgnoreCase) || (type is null && !users.Contains(value)))
        {
            membership.Members.Add(GroupId(value));
            inventory.Observe(new(GroupId(value), ObjectKind.Group, AppApi.Text(AppApi.String(member, "display")), Facet: Facets.Group));
        }
        else
        {
            membership.Members.Add(value);
            inventory.Observe(new(value, ObjectKind.User, AppApi.Text(AppApi.String(member, "display"))));
        }
    }

    /// <summary>The rights a permission assignment grants, as letters: r(ead), w(rite), d(elete).</summary>
    private static string Rights(JsonElement assignment)
    {
        static bool Granted(JsonElement value, string name) => AppApi.String(value, name) is { } state &&
            (state.Equals("ALLOWED", StringComparison.OrdinalIgnoreCase) || state.Equals("INHERITED", StringComparison.OrdinalIgnoreCase));
        return (Granted(assignment, "read") ? "r" : "") + (Granted(assignment, "write") ? "w" : "") + (Granted(assignment, "delete") ? "d" : "");
    }

    private static string RightsName(string rights) => string.Join(", ", rights.Select(r => r switch
    {
        'r' => "Read", 'w' => "Write", _ => "Delete"
    }));

    /// <summary>What a permission is limited to (categories, properties, owner), as d.velop names it.</summary>
    private static string? Restrictions(JsonElement permission)
    {
        if (!permission.TryGetProperty("restrictions", out var restrictions) || restrictions.ValueKind != JsonValueKind.Array) return null;
        var parts = restrictions.EnumerateArray()
            .Select(r => (Key: AppApi.String(r, "key"), Value: r.TryGetProperty("value", out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null))
            .Where(r => !string.IsNullOrEmpty(r.Key))
            .Select(r => string.IsNullOrEmpty(r.Value) ? r.Key! : $"{r.Key} = {r.Value}")
            .ToList();
        return parts.Count == 0 ? null : AppApi.Text(string.Join("; ", parts), 1500);
    }

    /// <summary>SCIM list pages: startIndex counts from 1; the list ends at totalResults or with a short page.</summary>
    private static async IAsyncEnumerable<JsonElement> ListAsync(AppSession session, string resource, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var start = 1;
        while (true)
        {
            var (document, _) = await session.GetAsync($"{Scim}{resource}?startIndex={start}&count={PageSize}", ct);
            int count;
            long? total;
            using (document)
            {
                var root = document!.RootElement;
                var items = Resources(root).Select(e => e.Clone()).ToList();
                total = AppApi.Number(root, "totalResults");
                count = items.Count;
                foreach (var item in items)
                    yield return item;
            }
            if (count == 0 || count < PageSize && total is null || total is { } all && start - 1 + count >= all)
                yield break;
            if (start > 10_000_000)
                throw new DirectoryFailure("dvelop.paging");
            start += count;
        }
    }

    /// <summary>The entries of a SCIM list, whether the server writes "Resources" (SCIM) or "resources" (d.velop's description).</summary>
    private static IEnumerable<JsonElement> Resources(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray();
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject())
                if (property.NameEquals("Resources") || property.NameEquals("resources"))
                    return property.Value.ValueKind == JsonValueKind.Array ? property.Value.EnumerateArray() : [];
        throw new DirectoryFailure("app.invalid-response");
    }

    private static IEnumerable<JsonElement> Embedded(JsonElement root, string name) =>
        root.TryGetProperty("_embedded", out var embedded) && embedded.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => e.Clone()).ToList()
            : [];

    private static string Id(JsonElement value) =>
        AppApi.Text(AppApi.String(value, "id"), 200) is { } id && !id.Contains(':', StringComparison.Ordinal)
            ? id : throw new DirectoryFailure("dvelop.invalid-id");

    private static IEnumerable<string> Values(JsonElement value, string name) =>
        value.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : AppApi.String(e, "value"))
                .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!)
            : [];

    /// <summary>The primary mail address, otherwise the first one.</summary>
    private static string? Mail(JsonElement user)
    {
        if (!user.TryGetProperty("emails", out var emails) || emails.ValueKind != JsonValueKind.Array) return null;
        var all = emails.EnumerateArray().ToList();
        var primary = all.FirstOrDefault(e => AppApi.Bool(e, "primary") == true);
        return AppApi.String(primary.ValueKind == JsonValueKind.Object ? primary : all.FirstOrDefault(), "value");
    }

    private static string? Name(JsonElement user) =>
        user.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.Object
            ? AppApi.Text(string.Join(' ', new[] { AppApi.String(name, "givenName"), AppApi.String(name, "familyName") }.Where(p => !string.IsNullOrWhiteSpace(p))))
            : null;

    /// <summary>The identity provider has no account state; SCIM 2.0 servers send "active".</summary>
    private static bool? Enabled(JsonElement user) => AppApi.Bool(user, "active");

    private static bool Is(DirectoryFailure error, string key) => Msg.TryDecode(error.Message, out var message) && message!.Key == key;
}
