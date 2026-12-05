using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Reviews;
using Microsoft.EntityFrameworkCore;

namespace Acre.Organization;

/// <summary>
/// Platform folders, group placement, owner assignments and schedule settings. Never writes to a directory.
/// Each change commits together with refreshed ownership alerts (so the dashboard is current at once) and then
/// signals the worker to re-route affected reviews.
/// </summary>
public sealed class OrganizationService(AcreDb db, AuditLog audit, OwnershipMonitor monitor, WorkerSignal signal)
{
    /// <summary>The most groups one bulk change may touch.</summary>
    public const int MaxBulk = 500;

    public async Task<long> SaveFolderAsync(long? id, string? name, long? parentId, string actor, CancellationToken ct)
    {
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is null)
            throw new UserError("err.folder-name");
        if (name.Length > 200)
            throw new UserError("err.folder-name-length");
        await using var tx = await db.WriteAsync(ct);
        var folders = await db.Folders.ToDictionaryAsync(f => f.Id, ct);
        Folder? folder = null;
        if (id is { } key && !folders.TryGetValue(key, out folder))
            throw new UserError("err.folder-missing");
        if (parentId is { } parent && (!folders.ContainsKey(parent) || (folder is not null && IsDescendantOrSelf(folders, parent, folder.Id))))
            throw new UserError("err.folder-parent");

        if (folder is null)
        {
            folder = new Folder { Name = name, ParentId = parentId };
            db.Folders.Add(folder);
            await db.SaveChangesAsync(ct);
            audit.Record(actor, "folder.create", $"folder:{folder.Id}");
        }
        else
        {
            if (folder.Name != name)
                audit.Record(actor, "folder.rename", $"folder:{folder.Id}");
            if (folder.ParentId != parentId)
                audit.Record(actor, "folder.move", $"folder:{folder.Id}");
            var moved = folder.ParentId != parentId;
            folder.Name = name;
            folder.ParentId = parentId;
            await CommitAsync(tx, moved, ct);
            return folder.Id;
        }
        await CommitAsync(tx, parentId is not null, ct);
        return folder.Id;
    }

    /// <summary>
    /// Deletes a folder. Its groups and subfolders move to its parent, or to the root; groups without their own owner
    /// then inherit from there. Returns the folder's name, its parent and how many groups and subfolders moved.
    /// </summary>
    public async Task<FolderRemoval> DeleteFolderAsync(long id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var folder = await db.Folders.FindAsync([id], ct) ?? throw new UserError("err.folder-missing");
        var children = await db.Folders.Where(f => f.ParentId == id).ToListAsync(ct);
        foreach (var child in children)
            child.ParentId = folder.ParentId;
        var groups = await db.GroupSettings.Where(g => g.FolderId == id).ToListAsync(ct);
        foreach (var group in groups)
            group.FolderId = folder.ParentId;
        // The references go first: the folder table restricts deleting a folder that is still referenced.
        await db.SaveChangesAsync(ct);
        db.Folders.Remove(folder);
        audit.Record(actor, "folder.delete", $"folder:{id} {folder.Name}");
        await CommitAsync(tx, true, ct);
        return new FolderRemoval(folder.Name, folder.ParentId, groups.Count, children.Count);
    }

    /// <summary>Sets or clears the explicit owner of several groups in one change. Returns how many groups changed.</summary>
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
        var found = await db.Objects.CountAsync(o => ids.Contains(o.Id) && o.Kind == ObjectKind.Group && !o.Foreign, ct);
        if (found != ids.Length)
            throw new UserError("err.group-missing");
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
            audit.Record(actor, ownerId is null ? "group.owner.clear" : "group.owner.assign", $"group:{id}");
            ++changed;
        }
        if (changed > 0)
            await CommitAsync(tx, true, ct);
        return changed;
    }

    /// <summary>Places several groups in a folder, or at the root, in one change. Returns how many groups moved.</summary>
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
        var found = await db.Objects.CountAsync(o => ids.Contains(o.Id) && o.Kind == ObjectKind.Group && !o.Foreign, ct);
        if (found != ids.Length)
            throw new UserError("err.group-missing");
        var settings = await db.GroupSettings.Where(g => ids.Contains(g.GroupId)).ToDictionaryAsync(g => g.GroupId, ct);
        var moved = 0;
        foreach (var id in ids)
        {
            if (settings.GetValueOrDefault(id) is not { } setting)
            {
                if (folderId is null)
                    continue;
                setting = new GroupSetting { GroupId = id };
                db.GroupSettings.Add(setting);
            }
            if (setting.FolderId == folderId)
                continue;
            setting.FolderId = folderId;
            audit.Record(actor, "group.move", $"group:{id}");
            ++moved;
        }
        if (moved > 0)
            await CommitAsync(tx, true, ct);
        return moved;
    }

    /// <summary>
    /// Moves every explicit assignment of one owner, on groups and folders, to another owner or clears them. Groups that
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
        foreach (var group in groups)
        {
            group.OwnerId = toId;
            audit.Record(actor, toId is null ? "group.owner.clear" : "group.owner.assign", $"group:{group.GroupId}");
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
        if (ownerId is { } user && !await IsEligibleOwnerAsync(user, ct))
            throw new UserError("err.owner-ineligible");
        folder.OwnerId = ownerId;
        audit.Record(actor, ownerId is null ? "folder.owner.clear" : "folder.owner.assign", $"folder:{folderId}");
        await CommitAsync(tx, true, ct);
        return true;
    }

    public Task<bool> SetGroupOwnerAsync(long groupId, long? ownerId, string actor, CancellationToken ct) =>
        UpdateGroupAsync(groupId, async setting =>
        {
            if (setting.OwnerId == ownerId)
                return false;
            if (ownerId is { } user && !await IsEligibleOwnerAsync(user, ct))
                throw new UserError("err.owner-ineligible");
            setting.OwnerId = ownerId;
            audit.Record(actor, ownerId is null ? "group.owner.clear" : "group.owner.assign", $"group:{groupId}");
            return true;
        }, ct);

    public Task<bool> MoveGroupAsync(long groupId, long? folderId, string actor, CancellationToken ct) =>
        UpdateGroupAsync(groupId, async setting =>
        {
            if (setting.FolderId == folderId)
                return false;
            if (folderId is { } folder && !await db.Folders.AnyAsync(f => f.Id == folder, ct))
                throw new UserError("err.folder-missing");
            setting.FolderId = folderId;
            audit.Record(actor, "group.move", $"group:{groupId}");
            return true;
        }, ct);

    public Task<bool> SetGroupScheduleAsync(long groupId, ScheduleRule? rule, string? pauseReason, string actor, CancellationToken ct) =>
        UpdateGroupAsync(groupId, setting =>
        {
            if (rule is not null && Schedule.Validate(rule) is { } error)
                throw new UserError(error);
            var json = rule is null ? null : ScheduleRule.Write(rule);
            if (setting.ScheduleJson == json && setting.PauseReason == pauseReason)
                return Task.FromResult(false);
            if (setting.ScheduleJson != json)
                audit.Record(actor, "group.schedule.change", $"group:{groupId}");
            if (setting.PauseReason != pauseReason)
                audit.Record(actor, pauseReason is null ? "group.schedule.resume" : "group.schedule.pause", $"group:{groupId}");
            setting.ScheduleJson = json;
            setting.PauseReason = pauseReason;
            return Task.FromResult(true);
        }, ct);

    public async Task<bool> SetGlobalScheduleAsync(ScheduleRule rule, string actor, CancellationToken ct)
    {
        if (Schedule.Validate(rule) is { } error)
            throw new UserError(error);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        var json = ScheduleRule.Write(rule);
        if (settings.ScheduleJson == json)
            return false;
        settings.ScheduleJson = json;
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

    private async Task<bool> UpdateGroupAsync(long groupId, Func<GroupSetting, Task<bool>> update, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        if (!await db.Objects.AnyAsync(o => o.Id == groupId && o.Kind == ObjectKind.Group && !o.Foreign, ct))
            throw new UserError("err.group-missing");
        var existing = await db.GroupSettings.FindAsync([groupId], ct);
        var setting = existing ?? new GroupSetting { GroupId = groupId };
        if (!await update(setting))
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

public sealed record FolderRemoval(string Name, long? ParentId, int Groups, int Folders);
