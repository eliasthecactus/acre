using System.Net;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace Acre.Web;

/// <summary>Stores the administration networks and trusted proxies and keeps <see cref="NetworkAccess"/> current.</summary>
public sealed class AccessSettings(AcreDb db, NetworkAccess access, AuditLog audit)
{
    public async Task LoadAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().Select(s => new { s.AdminNetworks, s.TrustedProxies }).SingleOrDefaultAsync(ct);
        access.Load(settings?.AdminNetworks, settings?.TrustedProxies);
    }

    /// <summary>
    /// Saves both lists. Refuses a combination that would lock out the administrator saving it: the address this request
    /// would have under the new proxies must lie in the new administration networks.
    /// </summary>
    public async Task<bool> SaveAsync(string? adminNetworks, string? trustedProxies, IPAddress? connection,
        StringValues forwardedFor, string actor, CancellationToken ct)
    {
        var admin = NetworkList.Normalize(adminNetworks);
        var proxies = NetworkList.Normalize(trustedProxies);
        var allowed = NetworkList.Parse(admin);
        var client = ClientAddress.Resolve(connection, NetworkList.Parse(proxies), forwardedFor);
        if (allowed.Count > 0 && !NetworkList.Contains(allowed, client))
            throw new UserError("err.network-self", client?.ToString() ?? "?");

        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.AdminNetworks == admin && settings.TrustedProxies == proxies)
            return false;
        if (settings.AdminNetworks != admin)
            audit.Record(actor, "access.admin-networks", Describe(allowed));
        if (settings.TrustedProxies != proxies)
            audit.Record(actor, "access.trusted-proxies", Describe(NetworkList.Parse(proxies)));
        settings.AdminNetworks = admin;
        settings.TrustedProxies = proxies;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        access.Load(admin, proxies);
        return true;
    }

    /// <summary>The new ranges in canonical form, so the activity shows what was allowed; empty for no restriction.</summary>
    private static string Describe(IReadOnlyList<IPNetwork> networks) => string.Join(", ", networks);
}
