using Acre.Data;

namespace Acre.Directory;

/// <summary>A group synchronized from an AD group (in Entra, Secret Server or d.velop), and that AD group.</summary>
public sealed class GroupLink
{
    public long CopyId { get; init; }
    public long OriginalId { get; init; }
}

/// <summary>
/// Entra Connect and Cloud Sync write the members of a synchronized group from AD, and Entra keeps the AD SID on the
/// copy. Secret Server does the same for the AD groups it synchronizes and keeps their object GUID, and the d.velop identity
/// provider reads AD groups under their object GUID. Such a copy gets no
/// reviews and no change handling of its own: the review of its AD group covers it. The link holds only while that AD
/// group is present in an enabled source, so a copy is never left without any review.
/// </summary>
public static class GroupLinks
{
    public static IQueryable<GroupLink> Query(AcreDb db) =>
        (from copy in db.Objects
         join copySource in db.Sources on copy.SourceId equals copySource.Id
         join original in db.Objects on copy.Sid equals original.Sid
         join originalSource in db.Sources on original.SourceId equals originalSource.Id
         where copy.Sid != null && copy.Kind == ObjectKind.Group && copySource.Kind == DirectoryKind.Entra &&
             original.Kind == ObjectKind.Group && !original.Missing && !original.Foreign &&
             originalSource.Kind == DirectoryKind.AdDs && originalSource.Enabled
         select new GroupLink { CopyId = copy.Id, OriginalId = original.Id })
        .Concat(
            from copy in db.Objects
            join copySource in db.Sources on copy.SourceId equals copySource.Id
            join original in db.Objects on copy.CopyOf equals original.ExternalId
            join originalSource in db.Sources on original.SourceId equals originalSource.Id
            where copy.CopyOf != null && copy.Kind == ObjectKind.Group &&
                (copySource.Kind == DirectoryKind.Delinea || copySource.Kind == DirectoryKind.DVelop) &&
                original.Kind == ObjectKind.Group && !original.Missing && !original.Foreign &&
                originalSource.Kind == DirectoryKind.AdDs && originalSource.Enabled
            select new GroupLink { CopyId = copy.Id, OriginalId = original.Id });
}
