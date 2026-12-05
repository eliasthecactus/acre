using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// Where an invitation goes. <see cref="Verified"/> routes may be used; an unverified one pauses delivery and raises
/// the owner condition. A <see cref="Pending"/> route has no recent live check yet: nothing is concluded from it,
/// no alert is raised, and the review keeps its state until the next pass has warmed the owner.
/// </summary>
internal readonly record struct Route(long? OwnerId, string? Address, string? Reason, bool Verified, bool Pending = false)
{
    public bool Matches(Review review) => Verified && OwnerId == review.RoutedOwnerId &&
        string.Equals(Address, review.RoutedEmail, StringComparison.Ordinal);
}

/// <summary>The owner a review routes to, read from live directory status cached by <see cref="OwnerDirectory"/>.</summary>
internal sealed class Ownership(AcreDb db, OwnerDirectory owners)
{
    /// <summary>Live checks for the owners of these groups. Runs without the write lock.</summary>
    internal async Task<IReadOnlyCollection<OwnerRequest>> RequestsAsync(IReadOnlyCollection<long> groupIds, CancellationToken ct)
    {
        if (groupIds.Count == 0)
            return [];
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var ids = groupIds.ToArray();
        var settings = await db.GroupSettings.AsNoTracking().Where(g => ids.Contains(g.GroupId)).ToArrayAsync(ct);
        var ownerIds = settings.Select(s => EffectiveOwner.Of(folders, s.OwnerId, s.FolderId)).OfType<long>().Distinct().ToArray();
        if (ownerIds.Length == 0)
            return [];
        var people = await (from person in db.Objects.AsNoTracking()
                            join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
                            where ownerIds.Contains(person.Id) && person.Kind == ObjectKind.User && !person.Foreign &&
                                source.Enabled && source.LastSuccessAt != null
                            select new { person.ExternalId, Source = source }).ToArrayAsync(ct);
        return people.Select(p => new OwnerRequest(p.Source, p.ExternalId)).ToArray();
    }

    /// <summary>Sources whose live owner checks keep failing, with the time of the first failure.</summary>
    internal IReadOnlyDictionary<long, DateTimeOffset> FailingSince() => owners.FailingSince();

    internal async Task WarmAsync(IReadOnlyCollection<long> groupIds, Freshness freshness, CancellationToken ct, TimeSpan? budget = null) =>
        await owners.WarmAsync(await RequestsAsync(groupIds, ct), freshness, ct, budget);

    /// <summary>Call with the write lock held. Never contacts a directory.</summary>
    internal async Task<Route> ReadAsync(Review review, GroupSetting? setting, Settings settings, Freshness freshness, CancellationToken ct)
    {
        if (review.ForceFallback)
            return new Route(null, settings.FallbackEmail, OwnerReasons.Forced, true);

        var ownerId = setting?.OwnerId;
        if (ownerId is null && setting?.FolderId is { } folderId)
            ownerId = EffectiveOwner.Of(await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct), null, folderId);
        if (ownerId is null)
            return new Route(null, settings.FallbackEmail, OwnerReasons.Unowned, true);

        var selected = await (from person in db.Objects.AsNoTracking()
                              join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
                              where person.Id == ownerId.Value && person.Kind == ObjectKind.User
                              select new { person.ExternalId, person.Foreign, Source = source }).SingleOrDefaultAsync(ct);
        if (selected is null || selected.Foreign)
            return new Route(null, settings.FallbackEmail, OwnerReasons.Missing, true);
        if (!selected.Source.Enabled)
            return new Route(null, settings.FallbackEmail, OwnerReasons.SourceDisabled, true);
        if (selected.Source.LastSuccessAt is null)
            return new Route(ownerId, null, OwnerReasons.Unverified, false);

        var rejected = ownerId == review.RejectedOwnerId;
        var live = owners.Peek(selected.Source, selected.ExternalId, freshness);
        return live?.Status switch
        {
            null when rejected => new Route(null, settings.FallbackEmail, OwnerReasons.Rejected, true),
            null => new Route(ownerId, null, OwnerReasons.Pending, false, Pending: true),
            OwnerStatus.Missing => new Route(null, settings.FallbackEmail, OwnerReasons.Missing, true),
            OwnerStatus.Disabled => new Route(null, settings.FallbackEmail, OwnerReasons.Disabled, true),
            OwnerStatus.Enabled when !Input.IsMailbox(live.Address) => new Route(null, settings.FallbackEmail, OwnerReasons.NoAddress, true),
            OwnerStatus.Enabled when rejected && string.Equals(live.Address, review.RejectedOwnerEmail, StringComparison.Ordinal) =>
                new Route(null, settings.FallbackEmail, OwnerReasons.Rejected, true),
            OwnerStatus.Enabled => new Route(ownerId, live.Address, null, true),
            _ when rejected => new Route(null, settings.FallbackEmail, OwnerReasons.Rejected, true),
            _ => new Route(ownerId, null, OwnerReasons.Unverified, false)
        };
    }
}
