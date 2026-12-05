using Acre.Data;
using Microsoft.EntityFrameworkCore;

namespace Acre.Administration;

/// <summary>One recorded membership change with the names of the group, member and source as they are now.</summary>
public sealed class ChangeRow
{
    public long Id { get; init; }
    public DateTimeOffset At { get; init; }
    public ChangeKind Kind { get; init; }
    public long SourceId { get; init; }
    public string Source { get; init; } = "";
    public DirectoryKind SourceKind { get; init; }
    public long GroupId { get; init; }
    public string GroupName { get; init; } = "";
    public string GroupExternalId { get; init; } = "";
    /// <summary>The folder the group is in now, not when the change happened.</summary>
    public long? FolderId { get; init; }
    public long? MemberId { get; init; }
    public string? MemberName { get; init; }
    public ObjectKind? MemberKind { get; init; }
    public string? MemberAddress { get; init; }
    public string? MemberExternalId { get; init; }

    public bool Added => Kind is ChangeKind.MemberAdded or ChangeKind.GroupAdded;
}

/// <summary>Queries over the change history recorded by directory syncs (see <see cref="MembershipChange"/>).</summary>
public static class ChangeHistory
{
    public static IQueryable<ChangeRow> Query(AcreDb db) =>
        from change in db.Changes.AsNoTracking()
        join directoryGroup in db.Objects.AsNoTracking() on change.GroupId equals directoryGroup.Id
        join source in db.Sources.AsNoTracking() on change.SourceId equals source.Id
        join config in db.GroupSettings.AsNoTracking() on change.GroupId equals config.GroupId into settings
        from config in settings.DefaultIfEmpty()
        join member in db.Objects.AsNoTracking() on change.MemberId equals (long?)member.Id into members
        from member in members.DefaultIfEmpty()
        select new ChangeRow
        {
            Id = change.Id, At = change.At, Kind = change.Kind, SourceId = source.Id, Source = source.Name, SourceKind = source.Kind,
            GroupId = directoryGroup.Id, GroupName = directoryGroup.Name, GroupExternalId = directoryGroup.ExternalId,
            FolderId = config == null ? null : config.FolderId,
            MemberId = change.MemberId, MemberName = member == null ? null : member.Name, MemberKind = member == null ? null : member.Kind,
            MemberAddress = member == null ? null : member.Address, MemberExternalId = member == null ? null : member.ExternalId
        };

    /// <summary>Changes of groups that are now in one of the folders.</summary>
    public static IQueryable<ChangeRow> InFolders(IQueryable<ChangeRow> rows, IReadOnlyCollection<long> folderIds) =>
        rows.Where(r => r.FolderId != null && folderIds.Contains(r.FolderId.Value));

    public static IOrderedQueryable<ChangeRow> Newest(IQueryable<ChangeRow> rows) => rows.OrderByDescending(r => r.At).ThenByDescending(r => r.Id);
}
