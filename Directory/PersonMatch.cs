using Acre.Data;
using Microsoft.EntityFrameworkCore;

namespace Acre.Directory;

/// <summary>The directory account (AD or Entra) that an application account belongs to.</summary>
public sealed record DirectoryPerson(long Id, string Name, string SourceName, DirectoryKind SourceKind, bool? Enabled);

/// <summary>
/// Matches application accounts (Abacus, Secret Server, d.velop) to users of the enabled AD and Entra sources: first by mail
/// address, then by sign-in name (an AD sAMAccountName, with "DOMAIN\" or "@domain" removed, or an Entra UPN). AD wins
/// over Entra when both match, because Entra usually holds a copy of the same AD account. No match is a finding too:
/// an application account nobody in the directory owns.
/// </summary>
public static class PersonMatch
{
    public static bool Applies(DirectoryKind kind) => kind is DirectoryKind.Abacus or DirectoryKind.Delinea or DirectoryKind.DVelop;

    public sealed record Account(long Id, string? Address, string? Login);

    public static async Task<Dictionary<long, DirectoryPerson?>> FindAsync(AcreDb db, IReadOnlyCollection<Account> accounts, CancellationToken ct)
    {
        var result = accounts.ToDictionary(a => a.Id, _ => (DirectoryPerson?)null);
        if (accounts.Count == 0)
            return result;
        var mails = accounts.Select(a => Mail(a.Address)).OfType<string>().Distinct().ToArray();
        var logins = accounts.SelectMany(a => Logins(a.Login)).Distinct().ToArray();
        var candidates = await (from person in db.Objects.AsNoTracking()
                                join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
                                where person.Kind == ObjectKind.User && !person.Missing && !person.Foreign && source.Enabled &&
                                      (source.Kind == DirectoryKind.AdDs || source.Kind == DirectoryKind.Entra) &&
                                      ((person.Address != null && mails.Contains(person.Address.ToLower())) ||
                                       (person.Login != null && logins.Contains(person.Login.ToLower())))
                                orderby source.Kind, person.Id
                                select new { person.Id, person.Name, person.Address, person.Login, person.Enabled, SourceName = source.Name, SourceKind = source.Kind })
            .ToListAsync(ct);
        foreach (var account in accounts)
        {
            var mail = Mail(account.Address);
            var names = Logins(account.Login).ToHashSet(StringComparer.Ordinal);
            // Mail first, AD before Entra (the order of the query), then the sign-in name.
            var match = candidates.FirstOrDefault(c => mail is not null && Mail(c.Address) == mail)
                ?? candidates.FirstOrDefault(c => c.Login is not null && names.Contains(c.Login.ToLowerInvariant()));
            if (match is not null)
                result[account.Id] = new DirectoryPerson(match.Id, match.Name, match.SourceName, match.SourceKind, match.Enabled);
        }
        return result;
    }

    private static string? Mail(string? address) => string.IsNullOrWhiteSpace(address) ? null : address.Trim().ToLowerInvariant();

    /// <summary>The forms a sign-in name can take in a directory: as written, without a domain prefix, without a UPN suffix.</summary>
    internal static IEnumerable<string> Logins(string? login)
    {
        if (string.IsNullOrWhiteSpace(login))
            yield break;
        var name = login.Trim().ToLowerInvariant();
        yield return name;
        if (name.LastIndexOf('\\') is > 0 and var slash && slash < name.Length - 1)
            yield return name[(slash + 1)..];
        if (name.IndexOf('@', StringComparison.Ordinal) is > 0 and var at)
            yield return name[..at];
    }
}
