using Acre.Data;

namespace Acre.Directory;

/// <summary>An Entra group synchronized from an AD group, and that AD group.</summary>
public sealed class GroupLink
{
    public long CopyId { get; init; }
    public long OriginalId { get; init; }
}

/// <summary>
/// Entra Connect and Cloud Sync write the members of a synchronized group from AD, and Entra keeps the AD SID on the
/// copy. Such a copy gets no reviews and no change handling of its own: the review of its AD group covers it. The link
/// holds only while that AD group is present in an enabled source, so a copy is never left without any review.
/// </summary>
public static class GroupLinks
{
    public static IQueryable<GroupLink> Query(AcreDb db) =>
        from copy in db.Objects
        join copySource in db.Sources on copy.SourceId equals copySource.Id
        join original in db.Objects on copy.Sid equals original.Sid
        join originalSource in db.Sources on original.SourceId equals originalSource.Id
        where copy.Sid != null && copy.Kind == ObjectKind.Group && copySource.Kind == DirectoryKind.Entra &&
            original.Kind == ObjectKind.Group && !original.Missing && !original.Foreign &&
            originalSource.Kind == DirectoryKind.AdDs && originalSource.Enabled
        select new GroupLink { CopyId = copy.Id, OriginalId = original.Id };
}
