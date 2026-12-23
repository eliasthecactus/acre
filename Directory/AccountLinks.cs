using Acre.Data;
using Microsoft.EntityFrameworkCore;

namespace Acre.Directory;

/// <summary>Accounts of the same person: the Entra copy of an AD account, and the directory account of an application account.</summary>
public static class AccountLinks
{
    /// <summary>
    /// Entra copies of AD accounts, matched by SID like <see cref="GroupLinks"/>. The AD account is reviewed in their place.
    /// </summary>
    public static IQueryable<GroupLink> Query(AcreDb db) =>
        from copy in db.Objects
        join copySource in db.Sources on copy.SourceId equals copySource.Id
        join original in db.Objects on copy.Sid equals original.Sid
        join originalSource in db.Sources on original.SourceId equals originalSource.Id
        where copy.Sid != null && copy.Kind == ObjectKind.User && copySource.Kind == DirectoryKind.Entra &&
            original.Kind == ObjectKind.User && !original.Missing && !original.Foreign &&
            originalSource.Kind == DirectoryKind.AdDs && originalSource.Enabled
        select new GroupLink { CopyId = copy.Id, OriginalId = original.Id };

    /// <summary>
    /// For each of these accounts, every account known to belong to the same person, itself included: nobody reviews their
    /// own account. Ids that are no accounts are left out.
    /// </summary>
    public static async Task<Dictionary<long, IReadOnlySet<long>>> SelfAsync(AcreDb db, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];
        var accounts = await (from account in db.Objects.AsNoTracking()
                              join source in db.Sources.AsNoTracking() on account.SourceId equals source.Id
                              where ids.Contains(account.Id) && account.Kind == ObjectKind.User
                              select new { account.Id, account.Sid, account.Address, account.Login, source.Kind }).ToArrayAsync(ct);
        var people = await PersonMatch.FindAsync(db, accounts.Where(a => PersonMatch.Applies(a.Kind))
            .Select(a => new PersonMatch.Account(a.Id, a.Address, a.Login)).ToArray(), ct);
        var matched = people.Values.OfType<DirectoryPerson>().Select(p => p.Id).Distinct().ToArray();
        var matchedSids = matched.Length == 0 ? [] : await db.Objects.AsNoTracking().Where(o => matched.Contains(o.Id) && o.Sid != null)
            .ToDictionaryAsync(o => o.Id, o => o.Sid!, ct);
        var sids = accounts.Select(a => a.Sid).OfType<string>().Concat(matchedSids.Values).Distinct().ToArray();
        var twins = (sids.Length == 0 ? [] : await db.Objects.AsNoTracking().Where(o => o.Kind == ObjectKind.User && o.Sid != null && sids.Contains(o.Sid))
            .Select(o => new { o.Id, o.Sid }).ToArrayAsync(ct)).ToLookup(o => o.Sid!, o => o.Id);
        return accounts.ToDictionary(a => a.Id, a =>
        {
            var self = new HashSet<long> { a.Id };
            if (a.Sid is { } sid)
                self.UnionWith(twins[sid]);
            if (people.GetValueOrDefault(a.Id) is { } person)
            {
                self.Add(person.Id);
                if (matchedSids.TryGetValue(person.Id, out var personSid))
                    self.UnionWith(twins[personSid]);
            }
            return (IReadOnlySet<long>)self;
        });
    }
}
