using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Notifications;
using Acre.Reviews;
using Microsoft.EntityFrameworkCore;

namespace Acre.Organization;

/// <summary>
/// Platform folders, group placement, owner assignments and schedule settings. Never writes to a directory.
/// Each change commits together with refreshed ownership alerts (so the dashboard is current at once) and then
/// signals the worker to re-route affected reviews.
/// </summary>
public sealed class OrganizationService(AcreDb db, AuditLog audit, AlertService alerts, OwnershipMonitor monitor, WorkerSignal signal)
{
    /// <summary>The most groups one bulk change may touch.</summary>
    public const int MaxBulk = 500;

    /// <summary>Creates a folder under <paramref name="parentId"/> (null: the root). Every new folder needs an owner.</summary>
    public async Task<long> CreateFolderAsync(string? name, long? parentId, long? ownerId, string actor, CancellationToken ct)
    {
        name = FolderName(name);
        if (ownerId is not { } owner)
            throw new UserError("err.folder-owner-required");
        await using var tx = await db.WriteAsync(ct);
        if (parentId is { } parent && !await db.Folders.AnyAsync(f => f.Id == parent, ct))
            throw new UserError("err.folder-parent");
        if (!await IsEligibleOwnerAsync(owner, ct))
            throw new UserError("err.owner-ineligible");
        var folder = new Folder { Name = name, ParentId = parentId, OwnerId = owner };
        db.Folders.Add(folder);
        await db.SaveChangesAsync(ct);
        audit.Record(actor, "folder.create", $"folder:{folder.Id}");
        audit.Record(actor, "folder.owner.assign", $"folder:{folder.Id}");
        // A new folder holds no groups yet, so nothing needs rerouting.
        await CommitAsync(tx, false, ct);
        return folder.Id;
    }

    /// <summary>Renames a folder.</summary>
    public async Task<bool> RenameFolderAsync(long id, string? name, string actor, CancellationToken ct)
    {
        name = FolderName(name);
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([id], ct) ?? throw new UserError("err.folder-missing");
        if (folder.Name == name)
            return false;
        folder.Name = name;
        audit.Record(actor, "folder.rename", $"folder:{folder.Id}");
        await CommitAsync(tx, false, ct);
        return true;
    }

    /// <summary>Moves a folder under another one (null: the root). Groups below it that inherit an owner are rerouted.</summary>
    public async Task<bool> MoveFolderAsync(long id, long? parentId, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var folders = await db.Folders.ToDictionaryAsync(f => f.Id, ct);
        if (!folders.TryGetValue(id, out var folder))
            throw new UserError("err.folder-missing");
        if (parentId is { } parent && (!folders.ContainsKey(parent) || IsDescendantOrSelf(folders, parent, folder.Id)))
            throw new UserError("err.folder-parent");
        if (folder.ParentId == parentId)
            return false;
        folder.ParentId = parentId;
        audit.Record(actor, "folder.move", $"folder:{folder.Id}");
        await CommitAsync(tx, true, ct);
        return true;
    }

    /// <summary>Renames and moves a folder together: both are checked first, and either both are saved or neither.</summary>
    public async Task<bool> UpdateFolderAsync(long id, string? name, long? parentId, string actor, CancellationToken ct)
    {
        name = FolderName(name);
        await using var tx = await db.WriteAsync(ct);
        var folders = await db.Folders.ToDictionaryAsync(f => f.Id, ct);
        if (!folders.TryGetValue(id, out var folder))
            throw new UserError("err.folder-missing");
        if (parentId is { } parent && (!folders.ContainsKey(parent) || IsDescendantOrSelf(folders, parent, folder.Id)))
            throw new UserError("err.folder-parent");
        var renamed = folder.Name != name;
        var moved = folder.ParentId != parentId;
        if (!renamed && !moved)
            return false;
        if (renamed)
        {
            folder.Name = name;
            audit.Record(actor, "folder.rename", $"folder:{folder.Id}");
        }
        if (moved)
        {
            folder.ParentId = parentId;
            audit.Record(actor, "folder.move", $"folder:{folder.Id}");
        }
        await CommitAsync(tx, moved, ct);
        return true;
    }

    private static string FolderName(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is null)
            throw new UserError("err.folder-name");
        if (name.Length > 200)
            throw new UserError("err.folder-name-length");
        return name;
    }

    /// <summary>
    /// Deletes a folder. Its subfolders and the groups placed in it by hand move to its parent, or to the root, and stay
    /// fixed there; groups without their own owner then inherit from there. Dynamic rules for the folder stay, but do
    /// nothing until they get a new one. The groups they placed are fixed in the parent too with <paramref name="keep"/>;
    /// otherwise, and always for a folder at the root, they are let go: another rule takes them, or they go to the root.
    /// </summary>
    public async Task<FolderRemoval> DeleteFolderAsync(long id, string actor, CancellationToken ct, bool? keep = null)
    {
        await using var tx = await db.WriteAsync(ct);
        var folders = await db.Folders.ToDictionaryAsync(f => f.Id, ct);
        var folder = folders.GetValueOrDefault(id) ?? throw new UserError("err.folder-missing");
        var groups = await db.GroupSettings.Where(g => g.FolderId == id).ToListAsync(ct);
        if (keep is null && folder.ParentId is not null && groups.Any(g => g.FolderRuleId is not null))
            throw new UserError("err.folder-delete-rules");
        var children = folders.Values.Where(f => f.ParentId == id).ToArray();
        foreach (var child in children)
            child.ParentId = folder.ParentId;
        var released = 0;
        foreach (var group in groups)
        {
            if (group.FolderRuleId is null || (keep == true && folder.ParentId is not null))
            {
                Fix(group, folder.ParentId);
                continue;
            }
            group.FolderId = null;
            group.FolderRuleId = null;
            ++released;
        }
        foreach (var rule in await db.FolderRules.Where(r => r.FolderId == id).ToListAsync(ct))
        {
            rule.FolderId = null;
            rule.LostFolder = Path(folders, folder);
            await FolderRules.AlertAsync(alerts, rule, false, ct);
        }
        // The references go first: the folder table restricts deleting a folder that is still referenced.
        await db.SaveChangesAsync(ct);
        db.Folders.Remove(folder);
        audit.Record(actor, "folder.delete", $"folder:{id} {folder.Name}");
        await db.SaveChangesAsync(ct);
        if (released > 0)
            await FolderRules.ApplyAsync(db, audit, actor, ct);
        await CommitAsync(tx, true, ct);
        return new FolderRemoval(folder.Name, folder.ParentId, groups.Count - released, children.Length, released);
    }

    private static string Path(IReadOnlyDictionary<long, Folder> folders, Folder folder)
    {
        var names = new Stack<string>([folder.Name]);
        for (var remaining = folders.Count; remaining > 0 && folder.ParentId is { } id && folders.TryGetValue(id, out var parent); --remaining)
            names.Push((folder = parent).Name);
        return string.Join(" / ", names);
    }

    /// <summary>Sets or clears the explicit owner of several groups or accounts in one change. Returns how many changed.</summary>
    public async Task<int> SetGroupOwnersAsync(IReadOnlyCollection<long> groupIds, long? ownerId, string actor, CancellationToken ct)
    {
        var ids = groupIds.Distinct().ToArray();
        if (ids.Length == 0)
            throw new UserError("err.bulk-none");
        if (ids.Length > MaxBulk)
            throw new UserError("err.bulk-many", MaxBulk);
        await using var tx = await db.WriteAsync(ct);
        if (ownerId is { } user && !await IsEligibleOwnerAsync(user, ct))
            throw new UserError("err.owner-ineligible");
        var kinds = await PlaceableAsync(ids, ct);
        var settings = await db.GroupSettings.Where(g => ids.Contains(g.GroupId)).ToDictionaryAsync(g => g.GroupId, ct);
        var changed = 0;
        foreach (var id in ids)
        {
            if (settings.GetValueOrDefault(id) is not { } setting)
            {
                if (ownerId is null)
                    continue;
                setting = new GroupSetting { GroupId = id };
                db.GroupSettings.Add(setting);
            }
            if (setting.OwnerId == ownerId)
                continue;
            setting.OwnerId = ownerId;
            RecordOwner(actor, kinds[id], id, ownerId);
            ++changed;
        }
        if (changed > 0)
            await CommitAsync(tx, true, ct);
        return changed;
    }

    /// <summary>Places several groups or accounts in a folder, or at the root, in one change. Returns how many moved.</summary>
    public async Task<int> MoveGroupsAsync(IReadOnlyCollection<long> groupIds, long? folderId, string actor, CancellationToken ct)
    {
        var ids = groupIds.Distinct().ToArray();
        if (ids.Length == 0)
            throw new UserError("err.bulk-none");
        if (ids.Length > MaxBulk)
            throw new UserError("err.bulk-many", MaxBulk);
        await using var tx = await db.WriteAsync(ct);
        if (folderId is { } folder && !await db.Folders.AnyAsync(f => f.Id == folder, ct))
            throw new UserError("err.folder-missing");
        var kinds = await PlaceableAsync(ids, ct);
        var settings = await db.GroupSettings.Where(g => ids.Contains(g.GroupId)).ToDictionaryAsync(g => g.GroupId, ct);
        var moved = 0;
        foreach (var id in ids)
        {
            if (settings.GetValueOrDefault(id) is not { } setting)
            {
                setting = new GroupSetting { GroupId = id };
                db.GroupSettings.Add(setting);
            }
            if (!Fix(setting, folderId))
                continue;
            Record(actor, kinds[id], id, "move");
            ++moved;
        }
        if (moved > 0)
            await CommitAsync(tx, true, ct);
        return moved;
    }

    /// <summary>
    /// Moves every explicit assignment of one owner, on groups, accounts and folders, to another owner or clears them. Groups that
    /// inherit through a folder follow that folder. Returns how many groups and folders changed.
    /// </summary>
    public async Task<(int Groups, int Folders)> ReassignOwnerAsync(long fromId, long? toId, string actor, CancellationToken ct)
    {
        if (toId == fromId)
            throw new UserError("err.owner-same");
        await using var tx = await db.WriteAsync(ct);
        if (toId is { } user && !await IsEligibleOwnerAsync(user, ct))
            throw new UserError("err.owner-ineligible");
        var groups = await db.GroupSettings.Where(g => g.OwnerId == fromId).ToListAsync(ct);
        var folders = await db.Folders.Where(f => f.OwnerId == fromId).ToListAsync(ct);
        // Folder owners can be replaced, not removed.
        if (toId is null && folders.Count > 0)
            throw new UserError("err.folder-owner-reassign", folders.Count);
        var ids = groups.Select(g => g.GroupId).ToArray();
        var kinds = await db.Objects.Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Kind, ct);
        foreach (var group in groups)
        {
            group.OwnerId = toId;
            RecordOwner(actor, kinds[group.GroupId], group.GroupId, toId);
        }
        foreach (var folder in folders)
        {
            folder.OwnerId = toId;
            audit.Record(actor, toId is null ? "folder.owner.clear" : "folder.owner.assign", $"folder:{folder.Id}");
        }
        if (groups.Count + folders.Count > 0)
            await CommitAsync(tx, true, ct);
        return (groups.Count, folders.Count);
    }

    public async Task<bool> SetFolderOwnerAsync(long folderId, long? ownerId, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([folderId], ct) ?? throw new UserError("err.folder-missing");
        if (folder.OwnerId == ownerId)
            return false;
        // An owner can be replaced, not removed: every folder that has one keeps one.
        if (ownerId is null)
            throw new UserError("err.folder-owner-required");
        if (!await IsEligibleOwnerAsync(ownerId.Value, ct))
            throw new UserError("err.owner-ineligible");
        folder.OwnerId = ownerId;
        audit.Record(actor, ownerId is null ? "folder.owner.clear" : "folder.owner.assign", $"folder:{folderId}");
        await CommitAsync(tx, true, ct);
        return true;
    }

    public Task<bool> SetGroupOwnerAsync(long groupId, long? ownerId, string actor, CancellationToken ct) =>
        UpdateGroupAsync(groupId, async (setting, kind) =>
        {
            if (setting.OwnerId == ownerId)
                return false;
            if (ownerId is { } user && !await IsEligibleOwnerAsync(user, ct))
                throw new UserError("err.owner-ineligible");
            setting.OwnerId = ownerId;
            RecordOwner(actor, kind, groupId, ownerId);
            return true;
        }, ct, accounts: true);

    public async Task<bool> MoveGroupAsync(long groupId, long? folderId, string actor, CancellationToken ct) =>
        await MoveGroupsAsync([groupId], folderId, actor, ct) > 0;

    /// <summary>The kind of each of these groups and accounts; refuses anything else.</summary>
    private async Task<Dictionary<long, ObjectKind>> PlaceableAsync(long[] ids, CancellationToken ct)
    {
        var kinds = await db.Objects.Where(o => ids.Contains(o.Id) && (o.Kind == ObjectKind.Group || o.Kind == ObjectKind.User) && !o.Foreign)
            .ToDictionaryAsync(o => o.Id, o => o.Kind, ct);
        return kinds.Count == ids.Length ? kinds : throw new UserError("err.group-missing");
    }

    private void RecordOwner(string actor, ObjectKind kind, long id, long? ownerId) =>
        Record(actor, kind, id, $"owner.{(ownerId is null ? "clear" : "assign")}");

    private void Record(string actor, ObjectKind kind, long id, string action)
    {
        var prefix = kind == ObjectKind.User ? "account" : "group";
        audit.Record(actor, $"{prefix}.{action}", $"{prefix}:{id}");
    }

    /// <summary>Places a group by hand, so dynamic rules leave it alone. False when it was already fixed there.</summary>
    private static bool Fix(GroupSetting setting, long? folderId)
    {
        var root = folderId is null;
        if (setting.FolderId == folderId && setting.FolderRuleId is null && setting.RootPinned == root)
            return false;
        setting.FolderId = folderId;
        setting.FolderRuleId = null;
        setting.RootPinned = root;
        return true;
    }

    /// <summary>
    /// Gives groups placed by hand back to the dynamic rules: the first matching rule places them, otherwise they go to the
    /// root. Returns how many groups were fixed before.
    /// </summary>
    public async Task<int> ReleaseGroupsAsync(IReadOnlyCollection<long> groupIds, string actor, CancellationToken ct)
    {
        var ids = groupIds.Distinct().ToArray();
        if (ids.Length == 0)
            throw new UserError("err.bulk-none");
        if (ids.Length > MaxBulk)
            throw new UserError("err.bulk-many", MaxBulk);
        await using var tx = await db.WriteAsync(ct);
        var kinds = await PlaceableAsync(ids, ct);
        var settings = await db.GroupSettings.Where(g => ids.Contains(g.GroupId) && g.FolderRuleId == null &&
            (g.FolderId != null || g.RootPinned)).ToListAsync(ct);
        if (settings.Count == 0)
            return 0;
        foreach (var setting in settings)
        {
            setting.FolderId = null;
            setting.RootPinned = false;
            Record(actor, kinds[setting.GroupId], setting.GroupId, "folder.release");
        }
        await db.SaveChangesAsync(ct);
        await FolderRules.ApplyAsync(db, audit, actor, ct);
        await CommitAsync(tx, true, ct);
        return settings.Count;
    }

    public Task<bool> SetGroupScheduleAsync(long groupId, ScheduleRule? rule, string? pauseReason, string actor, CancellationToken ct) =>
        UpdateGroupAsync(groupId, (setting, kind) =>
        {
            if (rule is not null && Schedule.Validate(rule) is { } error)
                throw new UserError(error);
            var json = rule is null ? null : ScheduleRule.Write(rule);
            // Compare the rules: the database returns the JSON in its own format.
            var same = setting.ScheduleJson is null ? rule is null : rule is not null && ScheduleRule.Read(setting.ScheduleJson) == rule;
            if (same && setting.PauseReason == pauseReason)
                return Task.FromResult(false);
            if (!same)
                Record(actor, kind, groupId, "schedule.change");
            if (setting.PauseReason != pauseReason)
                Record(actor, kind, groupId, pauseReason is null ? "schedule.resume" : "schedule.pause");
            setting.ScheduleJson = json;
            setting.PauseReason = pauseReason;
            return Task.FromResult(true);
        }, ct, accounts: true);

    public Task<bool> SetGroupChangePolicyAsync(long groupId, ChangePolicy? policy, string actor, CancellationToken ct) =>
        policy is { } value && !Enum.IsDefined(value) ? throw new UserError("err.change-policy") : UpdateGroupAsync(groupId, (setting, _) =>
        {
            if (setting.ChangePolicy == policy)
                return Task.FromResult(false);
            setting.ChangePolicy = policy;
            audit.Record(actor, "group.changes.policy", $"group:{groupId}");
            return Task.FromResult(true);
        }, ct);

    /// <summary>Sets or clears the description owners see when they review the group.</summary>
    public Task<bool> SetGroupDescriptionAsync(long groupId, string? description, string actor, CancellationToken ct)
    {
        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim().ReplaceLineEndings("\n");
        if (description?.Length > GroupDescription.MaxLength)
            throw new UserError("err.description-length", GroupDescription.MaxLength);
        return UpdateGroupAsync(groupId, (setting, kind) =>
        {
            if (setting.Description == description)
                return Task.FromResult(false);
            setting.Description = description;
            Record(actor, kind, groupId, description is null ? "description.clear" : "description.change");
            return Task.FromResult(true);
        }, ct, accounts: true);
    }

    /// <summary>Sets the schedule the folder's groups inherit, or clears it so they inherit from further up.</summary>
    public async Task<bool> SetFolderScheduleAsync(long folderId, ScheduleRule? rule, string actor, CancellationToken ct)
    {
        if (rule is not null && Schedule.Validate(rule) is { } error)
            throw new UserError(error);
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([folderId], ct) ?? throw new UserError("err.folder-missing");
        var json = rule is null ? null : ScheduleRule.Write(rule);
        // jsonb stores the rule normalized, so compare rules, not text.
        if (folder.ScheduleJson is null ? rule is null : rule is not null && ScheduleRule.Read(folder.ScheduleJson) == rule)
            return false;
        folder.ScheduleJson = json;
        audit.Record(actor, json is null ? "folder.schedule.clear" : "folder.schedule.change", $"folder:{folderId}");
        await CommitAsync(tx, true, ct);
        return true;
    }

    /// <summary>
    /// Ignores a folder for a reason, or with null reviews it again. The worker then cancels the open reviews of the groups
    /// in it and below; when it is reviewed again, they get their next review at the next occurrence.
    /// </summary>
    public async Task<bool> SetFolderIgnoredAsync(long folderId, string? reason, string actor, CancellationToken ct)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason?.Length > Folder.IgnoreReasonLength)
            throw new UserError("err.ignore-reason-length", Folder.IgnoreReasonLength);
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([folderId], ct) ?? throw new UserError("err.folder-missing");
        if (folder.IgnoreReason == reason)
            return false;
        folder.IgnoreReason = reason;
        audit.Record(actor, reason is null ? "folder.unignore" : "folder.ignore",
            $"folder:{folderId}", reason ?? "ok");
        await CommitAsync(tx, true, ct);
        return true;
    }

    public async Task<bool> SetFolderChangePolicyAsync(long folderId, ChangePolicy? policy, string actor, CancellationToken ct)
    {
        if (policy is { } value && !Enum.IsDefined(value))
            throw new UserError("err.change-policy");
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([folderId], ct) ?? throw new UserError("err.folder-missing");
        if (folder.ChangePolicy == policy)
            return false;
        folder.ChangePolicy = policy;
        audit.Record(actor, "folder.changes.policy", $"folder:{folderId}");
        await CommitAsync(tx, false, ct);
        return true;
    }

    /// <summary>The installation-wide change policy and the local times at which change summaries are mailed.</summary>
    public async Task<bool> SetGlobalChangesAsync(ChangePolicy policy, string? times, string actor, CancellationToken ct)
    {
        if (!Enum.IsDefined(policy))
            throw new UserError("err.change-policy");
        var parsed = ChangeMail.Parse(times) ?? throw new UserError("err.change-times");
        var value = ChangeMail.Write(parsed);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.ChangePolicy == policy && settings.ChangeMailTimes == value)
            return false;
        settings.ChangePolicy = policy;
        settings.ChangeMailTimes = value;
        audit.Record(actor, "changes.global.update", "organization");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> SetGlobalScheduleAsync(ScheduleRule rule, string actor, CancellationToken ct)
    {
        if (Schedule.Validate(rule) is { } error)
            throw new UserError(error);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (ScheduleRule.Read(settings.ScheduleJson) == rule)
            return false;
        settings.ScheduleJson = ScheduleRule.Write(rule);
        audit.Record(actor, "schedule.global.update", "organization");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        signal.RequestReconcile();
        return true;
    }

    /// <summary>Enabled, non-missing users of enabled sources with a successful sync. Users without mail may be assigned with a warning.</summary>
    public Task<bool> IsEligibleOwnerAsync(long userId, CancellationToken ct) =>
        (from person in db.Objects
         join source in db.Sources on person.SourceId equals source.Id
         where person.Id == userId && person.Kind == ObjectKind.User && !person.Missing && !person.Foreign &&
             person.Enabled == true && source.Enabled && source.LastSuccessAt != null
         select person.Id).AnyAsync(ct);

    /// <param name="accounts">Whether accounts have this setting too.</param>
    private async Task<bool> UpdateGroupAsync(long groupId, Func<GroupSetting, ObjectKind, Task<bool>> update, CancellationToken ct, bool accounts = false)
    {
        await using var tx = await db.WriteAsync(ct);
        if (await db.Objects.Where(o => o.Id == groupId && !o.Foreign).Select(o => (ObjectKind?)o.Kind).SingleOrDefaultAsync(ct) is not { } kind ||
            !(kind == ObjectKind.Group || (accounts && kind == ObjectKind.User)))
            throw new UserError("err.group-missing");
        var existing = await db.GroupSettings.FindAsync([groupId], ct);
        var setting = existing ?? new GroupSetting { GroupId = groupId };
        if (!await update(setting, kind))
            return false;
        if (existing is null)
            db.GroupSettings.Add(setting);
        await CommitAsync(tx, true, ct);
        return true;
    }

    private async Task CommitAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, bool hierarchyChanged, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        if (hierarchyChanged)
        {
            await monitor.SummarizeAsync(ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (hierarchyChanged)
            signal.RequestReconcile();
    }

    internal static bool IsDescendantOrSelf(IReadOnlyDictionary<long, Folder> folders, long? candidateId, long ancestorId)
    {
        for (var remaining = folders.Count + 1; remaining > 0 && candidateId is { } id; --remaining)
        {
            if (id == ancestorId)
                return true;
            candidateId = folders.TryGetValue(id, out var folder) ? folder.ParentId : null;
        }
        return false;
    }
}

public sealed record FolderRemoval(string Name, long? ParentId, int Groups, int Folders, int Released);
