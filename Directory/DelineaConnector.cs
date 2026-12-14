using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;

namespace Acre.Directory;

/// <summary>
/// Delinea Secret Server (on premises) through its REST API, signed in with an application account (OAuth2 password
/// grant). Reviewable access: groups, roles, folder permissions (per folder that does not inherit, one group per
/// combination of folder and secret role) and the permissions of secrets that do not inherit from their folder.
/// Read-only: only GET requests besides the token request.
/// </summary>
internal sealed class DelineaConnector(IHttpClientFactory clients, SecretBox secrets, TimeProvider clock, AppTokens tokens) : IDirectoryConnector
{
    internal const int PageSize = 500;
    private const int ReadConcurrency = 4;

    public DirectoryKind Kind => DirectoryKind.Delinea;

    public async Task TestAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        tokens.Forget(source);
        var session = await ConnectAsync(client, source, ct);
        // Each list the sync needs, one entry each: a missing role permission shows up here rather than in the first sync.
        foreach (var path in new[] { "api/v1/users?take=1", "api/v1/groups?take=1", "api/v1/roles?take=1", "api/v1/folders?take=1" })
        {
            var (document, _) = await session.GetAsync(path, ct);
            using (document)
                _ = Records(document!.RootElement).Count();
        }
    }

    public async Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct)
    {
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = await ConnectAsync(client, source, ct);
        var inventory = new DirectoryInventory();
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = ReadConcurrency };

        await foreach (var user in ListAsync(session, "api/v1/users?filter.includeInactive=true", ct))
        {
            var login = AppApi.Text(AppApi.String(user, "userName"), 256);
            inventory.Observe(new(Id(user, "id"), ObjectKind.User, AppApi.Text(AppApi.String(user, "displayName")) ?? login ?? Id(user, "id"),
                DirectoryAddress.Parse(AppApi.String(user, "emailAddress")), AppApi.Bool(user, "enabled"), HasMetadata: true, Login: login));
        }

        var synchronized = new List<string>();
        await foreach (var group in ListAsync(session, "api/v1/groups?filter.includeInactive=true", ct))
        {
            var id = Id(group, "id");
            inventory.Observe(new(GroupId(id), ObjectKind.Group, AppApi.Text(AppApi.String(group, "name")) ?? GroupId(id), HasMetadata: true,
                Enabled: AppApi.Bool(group, "enabled"), Facet: Facets.Group));
            if (AppApi.Bool(group, "synchronized") == true)
                synchronized.Add(id);
        }
        // AD groups that Secret Server synchronizes are copies: their GUID links them to the AD group, which is reviewed instead.
        await Parallel.ForEachAsync(synchronized, parallel, async (id, token) =>
        {
            var (document, _) = await session.GetAsync($"api/v1/groups/{id}", token, allowMissing: true);
            using (document)
            {
                if (document is null) return;
                var group = document.RootElement;
                lock (inventory.Objects)
                    inventory.Observe(new(GroupId(id), ObjectKind.Group, AppApi.Text(AppApi.String(group, "name")) ?? GroupId(id), HasMetadata: true,
                        Enabled: AppApi.Bool(group, "enabled"), Facet: Facets.Group, CopyOf: AppApi.String(group, "adGuid")));
            }
        });

        // Personal groups stand for one user; they are resolved to that user wherever they grant access.
        var personal = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        var roles = new List<(string Id, string Name)>();
        await foreach (var role in ListAsync(session, "api/v1/roles?filter.includeInactive=true", ct))
        {
            var id = Id(role, "id");
            var name = AppApi.Text(AppApi.String(role, "name")) ?? id;
            roles.Add((id, name));
            inventory.Observe(new(RoleId(id), ObjectKind.Group, name, HasMetadata: true, Enabled: AppApi.Bool(role, "enabled"), Facet: Facets.Role));
            inventory.Groups[RoleId(id)] = new();
        }
        await Parallel.ForEachAsync(roles, parallel, async (role, token) =>
        {
            var membership = inventory.Groups[RoleId(role.Id)];
            try
            {
                await foreach (var entry in ListAsync(session, $"api/v1/roles/{role.Id}/groups", token))
                {
                    var group = Id(entry, "groupId");
                    if (AppApi.Bool(entry, "personal") == true)
                        personal.TryAdd(group, null);
                    else
                        lock (inventory.Objects)
                            inventory.Observe(new(GroupId(group), ObjectKind.Group, AppApi.Text(AppApi.String(entry, "name")), Facet: Facets.Group));
                    lock (membership.Members) membership.Members.Add(GroupId(group));
                }
            }
            catch (DirectoryFailure error) { membership.Incomplete(Decode(error)); }
        });

        var folders = await ReadFoldersAsync(session, inventory, parallel, ct);
        await ReadSecretsAsync(session, inventory, folders, parallel, ct);

        // Personal groups: find their user. Other groups: read their members, including groups only met in a role or permission.
        await Parallel.ForEachAsync(personal.Keys.ToArray(), parallel, async (group, token) =>
        {
            try
            {
                await foreach (var entry in ListAsync(session, $"api/v1/groups/{group}/users?filter.includeInactiveUsersForGroup=true", token))
                {
                    personal[group] = Id(entry, "userId");
                    break;
                }
            }
            catch (DirectoryFailure) { personal[group] = null; }
        });
        var groups = inventory.Objects.Values.Where(o => o.Kind == ObjectKind.Group && o.Id.StartsWith("group:", StringComparison.Ordinal) &&
            !personal.ContainsKey(o.Id[6..])).Select(o => o.Id).ToArray();
        foreach (var id in groups)
            inventory.Groups.TryAdd(id, new());
        await Parallel.ForEachAsync(groups, parallel, async (id, token) =>
        {
            var membership = inventory.Groups[id];
            try
            {
                await foreach (var entry in ListAsync(session, $"api/v1/groups/{id[6..]}/users?filter.includeInactiveUsersForGroup=true", token))
                {
                    var user = Id(entry, "userId");
                    membership.Members.Add(user);
                    lock (inventory.Objects)
                        inventory.Observe(new(user, ObjectKind.User, AppApi.Text(AppApi.String(entry, "displayName")) ?? AppApi.String(entry, "userName")));
                }
            }
            catch (DirectoryFailure error) { membership.Incomplete(Decode(error)); }
        });

        // Replace personal groups by their users; one that could not be resolved leaves its grant incomplete.
        foreach (var (groupId, membership) in inventory.Groups)
        {
            foreach (var member in membership.Members.Where(m => m.StartsWith("group:", StringComparison.Ordinal) && personal.ContainsKey(m[6..])).ToArray())
            {
                membership.Members.Remove(member);
                if (personal[member[6..]] is { } user)
                    membership.Members.Add(user);
                else
                    membership.Incomplete("delinea.personal-unresolved");
            }
        }
        foreach (var group in personal.Keys)
            inventory.Objects.Remove(GroupId(group));
        inventory.EnumeratedKinds.UnionWith([ObjectKind.Group, ObjectKind.User]);
        return inventory;
    }

    public async Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
    {
        if (!long.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return new(OwnerStatus.Unverified);
        using var client = clients.CreateClient(AppApi.HttpClientName);
        var session = await ConnectAsync(client, source, ct);
        var (document, _) = await session.GetAsync($"api/v1/users/{id}?includeInactive=true", ct, allowMissing: true);
        using (document)
        {
            if (document is null) return new(OwnerStatus.Missing);
            return DirectoryAddress.Owner(AppApi.Bool(document.RootElement, "enabled"), AppApi.String(document.RootElement, "emailAddress"));
        }
    }

    internal static string GroupId(string id) => $"group:{id}";
    internal static string RoleId(string id) => $"role:{id}";
    internal static string FolderId(string id, string folderRole, string secretRole) => $"folder:{id}:{folderRole}:{secretRole}";
    internal static string SecretId(string id, string role) => $"secret:{id}:{role}";

    private sealed record FolderInfo(string Id, string Path, string? Parent, bool Inherits);

    /// <summary>
    /// Folders that set their own permissions (and root folders) become one group per pair of folder and secret role.
    /// Subfolders that inherit are covered by them; the detail says how many there are.
    /// </summary>
    private static async Task<Dictionary<string, FolderInfo>> ReadFoldersAsync(AppSession session, DirectoryInventory inventory,
        ParallelOptions parallel, CancellationToken ct)
    {
        var folders = new Dictionary<string, FolderInfo>(StringComparer.Ordinal);
        await foreach (var folder in ListAsync(session, "api/v1/folders", ct))
        {
            var id = Id(folder, "id");
            var parent = AppApi.Number(folder, "parentFolderId") is > 0 and var p ? p.ToString(CultureInfo.InvariantCulture) : null;
            folders[id] = new FolderInfo(id, AppApi.Text(AppApi.String(folder, "folderPath")) ?? AppApi.Text(AppApi.String(folder, "folderName")) ?? id,
                parent, AppApi.Bool(folder, "inheritPermissions") != false);
        }
        string? Owner(FolderInfo folder)
        {
            // The folder whose permissions apply: walk up while folders inherit, guarding against cycles.
            var current = folder;
            for (var depth = 0; depth < 256; depth++)
            {
                if (!current.Inherits || current.Parent is null || !folders.TryGetValue(current.Parent, out var parent))
                    return current.Id;
                current = parent;
            }
            return null;
        }
        var heirs = folders.Values.Select(f => (Folder: f, Owner: Owner(f))).Where(x => x.Owner is not null && x.Owner != x.Folder.Id)
            .GroupBy(x => x.Owner!).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var owning = folders.Values.Where(f => Owner(f) == f.Id).ToArray();

        await Parallel.ForEachAsync(owning, parallel, async (folder, token) =>
        {
            var grants = new List<JsonElement>();
            Msg? failure = null;
            try
            {
                await foreach (var entry in ListAsync(session, $"api/v1/folder-permissions?filter.folderId={folder.Id}", token))
                    grants.Add(entry);
            }
            catch (DirectoryFailure error) { failure = Decode(error); }
            var detail = heirs.TryGetValue(folder.Id, out var count) ? new Msg("delinea.folder-heirs", count).Encode() : null;
            lock (inventory.Objects)
            {
                if (failure is not null)
                {
                    // Unreadable: one placeholder that blocks reviews of this folder instead of silently showing nothing,
                    // and the folder's known role groups stay as they were instead of counting as removed.
                    inventory.MarkUnread($"folder:{folder.Id}:", failure);
                    var id = FolderId(folder.Id, "?", "?");
                    inventory.Observe(new(id, ObjectKind.Group, folder.Path, HasMetadata: true, Facet: Facets.Folder, Detail: detail));
                    var blocked = new GroupMembership();
                    blocked.Incomplete(failure);
                    inventory.Groups[id] = blocked;
                    return;
                }
                foreach (var pair in grants.GroupBy(g => (Folder: Role(g, "folderAccessRole"), Secret: Role(g, "secretAccessRole"))))
                {
                    var id = FolderId(folder.Id, pair.Key.Folder.Id, pair.Key.Secret.Id);
                    inventory.Observe(new(id, ObjectKind.Group, $"{folder.Path} (Folder: {pair.Key.Folder.Name}, Secrets: {pair.Key.Secret.Name})",
                        HasMetadata: true, Facet: Facets.Folder, Detail: detail));
                    inventory.Groups[id] = Members(inventory, pair);
                }
            }
        });
        return folders;
    }

    /// <summary>Secrets that do not inherit their folder's permissions: one group per secret role.</summary>
    private static async Task ReadSecretsAsync(AppSession session, DirectoryInventory inventory,
        Dictionary<string, FolderInfo> folders, ParallelOptions parallel, CancellationToken ct)
    {
        var own = new List<(string Id, string Name)>();
        var path = "api/v2/secrets?filter.includeInactive=false&filter.doNotCalculateTotal=true";
        var (probe, _) = await session.GetAsync(path + "&take=1", ct, allowMissing: true);
        probe?.Dispose();
        if (probe is null)
            path = "api/v1/secrets?filter.includeInactive=false"; // Before 11.3.
        await foreach (var secret in ListAsync(session, path, ct))
        {
            if (AppApi.Bool(secret, "inheritsPermissions") != false)
                continue;
            var folder = AppApi.Number(secret, "folderId") is > 0 and var f && folders.TryGetValue(f.ToString(CultureInfo.InvariantCulture), out var info)
                ? info.Path : AppApi.Text(AppApi.String(secret, "folderPath"));
            var name = AppApi.Text(AppApi.String(secret, "name")) ?? Id(secret, "id");
            own.Add((Id(secret, "id"), folder is null ? name : $"{folder.TrimEnd('\\')}\\{name}"));
        }
        await Parallel.ForEachAsync(own, parallel, async (secret, token) =>
        {
            var grants = new List<JsonElement>();
            Msg? failure = null;
            try
            {
                await foreach (var entry in ListAsync(session, $"api/v1/secret-permissions?filter.secretId={secret.Id}", token))
                    grants.Add(entry);
            }
            catch (DirectoryFailure error) { failure = Decode(error); }
            lock (inventory.Objects)
            {
                if (failure is not null)
                {
                    inventory.MarkUnread($"secret:{secret.Id}:", failure);
                    var id = SecretId(secret.Id, "?");
                    inventory.Observe(new(id, ObjectKind.Group, secret.Name, HasMetadata: true, Facet: Facets.Secret));
                    var blocked = new GroupMembership();
                    blocked.Incomplete(failure);
                    inventory.Groups[id] = blocked;
                    return;
                }
                foreach (var role in grants.GroupBy(g => Role(g, "secretAccessRole")))
                {
                    var id = SecretId(secret.Id, role.Key.Id);
                    inventory.Observe(new(id, ObjectKind.Group, $"{secret.Name} ({role.Key.Name})", HasMetadata: true, Facet: Facets.Secret));
                    inventory.Groups[id] = Members(inventory, role);
                }
            }
        });
    }

    /// <summary>The users and groups of permission entries. Called under the inventory lock.</summary>
    private static GroupMembership Members(DirectoryInventory inventory, IEnumerable<JsonElement> grants)
    {
        var membership = new GroupMembership();
        foreach (var grant in grants)
        {
            if (AppApi.Number(grant, "userId") is > 0 and var user)
            {
                var id = user.ToString(CultureInfo.InvariantCulture);
                membership.Members.Add(id);
                inventory.Observe(new(id, ObjectKind.User, AppApi.Text(AppApi.String(grant, "knownAs")) ?? AppApi.String(grant, "userName")));
            }
            else if (AppApi.Number(grant, "groupId") is > 0 and var group)
            {
                var id = group.ToString(CultureInfo.InvariantCulture);
                membership.Members.Add(GroupId(id));
                // A group the list did not return is read like the others once all grants are known.
                inventory.Observe(new(GroupId(id), ObjectKind.Group, AppApi.Text(AppApi.String(grant, "groupName")), Facet: Facets.Group));
            }
            else membership.Incomplete("delinea.grant-unknown");
        }
        return membership;
    }

    private static (string Id, string Name) Role(JsonElement grant, string prefix)
    {
        var id = AppApi.Number(grant, prefix + "Id")?.ToString(CultureInfo.InvariantCulture) ?? "0";
        return (id, AppApi.Text(AppApi.String(grant, prefix + "Name"), 60) ?? "None");
    }

    private async Task<AppSession> ConnectAsync(HttpClient client, DirectorySource source, CancellationToken ct)
    {
        var root = AppApi.BaseUri(source);
        if (string.IsNullOrWhiteSpace(source.BindName))
            throw new DirectoryFailure("delinea.user-missing");
        await tokens.GetAsync(source, false, token => RequestTokenAsync(client, source, root, token), ct);
        return new AppSession(client, root, (renew, token) => tokens.GetAsync(source, renew, t => RequestTokenAsync(client, source, root, t), token), clock);
    }

    /// <summary>The password grant at /oauth2/token. "DOMAIN\user" signs in a domain account; application accounts are local.</summary>
    private async Task<(string, TimeSpan)> RequestTokenAsync(HttpClient client, DirectorySource source, Uri root, CancellationToken ct)
    {
        var password = AppApi.OpenSecret(secrets, source.Secret) ?? throw new DirectoryFailure("app.no-credential");
        var name = source.BindName!.Trim();
        var fields = new Dictionary<string, string> { ["grant_type"] = "password", ["password"] = password };
        if (name.IndexOf('\\', StringComparison.Ordinal) is > 0 and var slash)
        {
            fields["domain"] = name[..slash];
            fields["username"] = name[(slash + 1)..];
        }
        else fields["username"] = name;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "oauth2/token")) { Content = new FormUrlEncodedContent(fields) };
        using var response = await AppApi.SendAsync(client, request, ct);
        if (!response.IsSuccessStatusCode)
            throw new DirectoryFailure(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                ? "delinea.auth-failed" : "app.failed", (int)response.StatusCode);
        using var document = await AppApi.ReadJsonAsync(response, ct);
        var token = AppApi.String(document.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new DirectoryFailure("app.no-token");
        return (token, AppTokens.Lifetime(document.RootElement));
    }

    /// <summary>Pages with skip and take until hasNext is false. A page that does not advance stops the read.</summary>
    internal static async IAsyncEnumerable<JsonElement> ListAsync(AppSession session, string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var skip = 0;
        var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        for (var pages = 0; ; pages++)
        {
            if (pages > 100_000)
                throw new DirectoryFailure("delinea.paging");
            var (document, _) = await session.GetAsync($"{path}{separator}skip={skip}&take={PageSize}", ct);
            using (document)
            {
                var root = document!.RootElement;
                var count = 0;
                foreach (var item in Records(root))
                {
                    count++;
                    yield return item.Clone();
                }
                if (AppApi.Bool(root, "hasNext") != true || count == 0)
                    yield break;
                var next = AppApi.Number(root, "nextSkip") is { } n && n > skip ? (int)n : skip + count;
                if (next <= skip)
                    throw new DirectoryFailure("delinea.paging");
                skip = next;
            }
        }
    }

    private static IEnumerable<JsonElement> Records(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
            return records.EnumerateArray();
        if (root.ValueKind == JsonValueKind.Object && AppApi.Bool(root, "success") == false)
            throw new DirectoryFailure("delinea.request-failed");
        throw new DirectoryFailure("app.invalid-response");
    }

    private static string Id(JsonElement value, string name) =>
        AppApi.Number(value, name) is > 0 and var id ? id.ToString(CultureInfo.InvariantCulture) : throw new DirectoryFailure("delinea.invalid-id");

    private static Msg Decode(DirectoryFailure error) =>
        Msg.TryDecode(error.Message, out var message) ? message! : new Msg("app.failed", 0);
}
