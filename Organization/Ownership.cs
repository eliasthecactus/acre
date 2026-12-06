using System.Buffers.Binary;
using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Organization;

/// <summary>Why a review is routed to the fallback mailbox, or cannot be routed yet. Stored as encoded messages.</summary>
public static class OwnerReasons
{
    public static readonly string Forced = new Msg("route.forced").Encode();
    public static readonly string Rejected = new Msg("route.rejected").Encode();
    public static readonly string Unowned = new Msg("route.unowned").Encode();
    public static readonly string Missing = new Msg("route.missing").Encode();
    public static readonly string Disabled = new Msg("route.disabled").Encode();
    public static readonly string SourceDisabled = new Msg("route.source-disabled").Encode();
    public static readonly string NoAddress = new Msg("route.no-address").Encode();
    public static readonly string Unverified = new Msg("route.unverified").Encode();
    public static readonly string Pending = new Msg("route.pending").Encode();
}

/// <summary>Effective owner resolution: the group's own assignment, otherwise the nearest ancestor folder with one.</summary>
public static class EffectiveOwner
{
    public static (long? OwnerId, long? FromFolder) Resolve(IReadOnlyDictionary<long, Folder> folders, long? explicitOwner, long? folderId)
    {
        if (explicitOwner is { } owner)
            return (owner, null);
        // The tree rejects cycles; the bounded walk also protects readers of manually restored data.
        for (var remaining = folders.Count; remaining > 0 && folderId is { } id && folders.TryGetValue(id, out var folder); --remaining)
        {
            if (folder.OwnerId is { } inherited)
                return (inherited, folder.Id);
            folderId = folder.ParentId;
        }
        return (null, null);
    }

    public static long? Of(IReadOnlyDictionary<long, Folder> folders, long? explicitOwner, long? folderId) =>
        Resolve(folders, explicitOwner, folderId).OwnerId;
}

/// <summary>
/// Settings that groups inherit from their folders: the nearest folder up the tree that sets one wins, then the
/// installation-wide value. A group's own value always comes first.
/// </summary>
public static class FolderInheritance
{
    public static (string? Json, long? FromFolder) Schedule(IReadOnlyDictionary<long, Folder> folders, long? folderId) =>
        Nearest(folders, folderId, f => f.ScheduleJson is not null) is { } folder ? (folder.ScheduleJson, folder.Id) : (null, null);

    public static (ChangePolicy? Policy, long? FromFolder) Policy(IReadOnlyDictionary<long, Folder> folders, long? folderId) =>
        Nearest(folders, folderId, f => f.ChangePolicy is not null) is { } folder ? (folder.ChangePolicy, folder.Id) : (null, null);

    /// <summary>The schedule a group follows: its own, its nearest folder's, or the installation's.</summary>
    public static string ScheduleJson(IReadOnlyDictionary<long, Folder> folders, GroupSetting? setting, Settings settings) =>
        setting?.ScheduleJson ?? Schedule(folders, setting?.FolderId).Json ?? settings.ScheduleJson;

    public static ChangePolicy ChangePolicy(IReadOnlyDictionary<long, Folder> folders, ChangePolicy? own, long? folderId, ChangePolicy global) =>
        own ?? Policy(folders, folderId).Policy ?? global;

    private static Folder? Nearest(IReadOnlyDictionary<long, Folder> folders, long? folderId, Func<Folder, bool> has)
    {
        // Bounded like EffectiveOwner: the tree rejects cycles, restored data might not.
        for (var remaining = folders.Count; remaining > 0 && folderId is { } id && folders.TryGetValue(id, out var folder); --remaining)
        {
            if (has(folder))
                return folder;
            folderId = folder.ParentId;
        }
        return null;
    }
}

/// <summary>
/// Keeps ownership alerts current from cached directory data: a batched summary of unowned groups and one
/// condition per group whose assigned owner is unusable. Active reviews are verified live by the Reviews module.
/// </summary>
public sealed class OwnershipMonitor(AcreDb db, AlertService alerts)
{
    /// <summary>Call with the write lock held.</summary>
    public async Task SummarizeAsync(CancellationToken ct)
    {
        if (!await db.Settings.AnyAsync(ct))
            return;
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var activeGroups = (await db.Reviews.AsNoTracking().Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .Select(r => r.GroupId).ToArrayAsync(ct)).ToHashSet();
        var selected = await (from directoryGroup in db.Objects.AsNoTracking()
                              join source in db.Sources.AsNoTracking() on directoryGroup.SourceId equals source.Id
                              join config in db.GroupSettings.AsNoTracking() on directoryGroup.Id equals config.GroupId into configurations
                              from config in configurations.DefaultIfEmpty()
                              where source.Enabled && !directoryGroup.Missing && !directoryGroup.Foreign && directoryGroup.Kind == ObjectKind.Group &&
                                  // An Entra copy of an AD group needs no owner: the AD group's owner reviews it.
                                  !GroupLinks.Query(db).Any(l => l.CopyId == directoryGroup.Id)
                              orderby directoryGroup.Id
                              select new { directoryGroup.Id, OwnerId = config == null ? null : config.OwnerId,
                                  FolderId = config == null ? null : config.FolderId }).ToArrayAsync(ct);
        var assignments = new (long GroupId, long? OwnerId)[selected.Length];
        var ownerIds = new HashSet<long>();
        var unowned = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[sizeof(long)];
        for (var i = 0; i < selected.Length; ++i)
        {
            var group = selected[i];
            var owner = EffectiveOwner.Of(folders, group.OwnerId, group.FolderId);
            assignments[i] = (group.Id, owner);
            if (owner is { } id)
            {
                if (!activeGroups.Contains(group.Id))
                    ownerIds.Add(id);
            }
            else
            {
                ++unowned;
                BinaryPrimitives.WriteInt64LittleEndian(bytes, group.Id);
                digest.AppendData(bytes);
            }
        }

        var ownerKeys = ownerIds.ToArray();
        var people = await (from person in db.Objects.AsNoTracking()
                            join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
                            where ownerKeys.Contains(person.Id) && person.Kind == ObjectKind.User
                            select new { person.Id, person.Missing, person.Foreign, person.Enabled, person.Address,
                                SourceEnabled = source.Enabled, Synced = source.LastSuccessAt != null })
            .ToDictionaryAsync(p => p.Id, ct);
        var existingAlertKeys = (await db.Alerts.AsNoTracking().Where(a => a.ClearedAt == null && a.Key.StartsWith("owner:group:"))
            .Select(a => a.Key).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var remainingAlertKeys = new HashSet<string>(existingAlertKeys, StringComparer.Ordinal);
        foreach (var (groupId, ownerId) in assignments)
        {
            var key = Key(groupId);
            remainingAlertKeys.Remove(key);
            if (activeGroups.Contains(groupId))
                continue; // Active reviews use live status, not a possibly outdated cached owner record.
            string? reason = null;
            if (ownerId is { } id)
            {
                reason = !people.TryGetValue(id, out var person) || person.Foreign ? OwnerReasons.Missing
                    : !person.SourceEnabled ? OwnerReasons.SourceDisabled
                    : !person.Synced ? OwnerReasons.Unverified
                    : person.Missing ? OwnerReasons.Missing
                    : person.Enabled == false ? OwnerReasons.Disabled
                    : person.Enabled is null ? OwnerReasons.Unverified
                    : !Input.IsMailbox(person.Address) ? OwnerReasons.NoAddress : null;
            }
            if (reason is not null || existingAlertKeys.Contains(key))
                await SetGroupAlertAsync(groupId, reason, ct);
        }
        foreach (var key in remainingAlertKeys)
            await alerts.SetAsync(key, null, null, ct);

        var link = unowned == 0 ? null : "/Admin/Groups?unowned=true&revision=" + Convert.ToHexString(digest.GetHashAndReset());
        await alerts.SetAsync("owner:unowned", unowned == 0 ? null : new Msg("alert.unowned", unowned), link, ct);
    }

    /// <summary>Opens or clears the per-group owner condition. Unowned and administrator-forced fallback are not owner problems.</summary>
    public Task SetGroupAlertAsync(long groupId, string? reason, CancellationToken ct) =>
        // A failing live check is a directory problem, not a group problem: one alert per source covers it (ReviewService).
        alerts.SetAsync(Key(groupId), reason is null || reason == OwnerReasons.Unowned || reason == OwnerReasons.Forced || reason == OwnerReasons.Pending ||
            reason == OwnerReasons.Unverified
            ? null : new Msg("alert.group", groupId, reason), $"/Admin/Group/{groupId}", ct);

    private static string Key(long groupId) => $"owner:group:{groupId}";
}
