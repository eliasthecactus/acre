using System.Security.Cryptography.X509Certificates;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Acre.Certificates;

/// <summary>Uploads and removes the certificate authorities trusted for outgoing connections.</summary>
public sealed class TrustService(AcreDb db, TrustStore store, AuditLog audit, TimeProvider clock)
{
    public const int MaxCertificates = 50;

    public async Task LoadAsync(CancellationToken ct) =>
        store.Load(await db.TrustedCertificates.AsNoTracking().Select(t => t.Pem).ToListAsync(ct));

    public Task<List<TrustedCertificate>> ListAsync(CancellationToken ct) =>
        db.TrustedCertificates.AsNoTracking().OrderBy(t => t.Subject).ThenBy(t => t.NotAfter).ToListAsync(ct);

    /// <summary>Adds every authority in the file. Returns how many were new and how many were already trusted.</summary>
    public async Task<(int Added, int Known)> AddAsync(byte[] file, string actor, CancellationToken ct)
    {
        var certificates = CertificateAuthority.ReadPublic(file);
        var now = clock.GetUtcNow();
        foreach (var certificate in certificates)
        {
            // An authority, or a self-signed server certificate that is trusted on its own.
            var authority = certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority);
            if (!authority && !TrustStore.SelfIssued(certificate))
                throw new UserError("err.trust-not-ca", certificate.Subject);
            if (certificate.NotAfter.ToUniversalTime() <= now.UtcDateTime)
                throw new UserError("err.trust-expired", certificate.Subject, new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
        }

        await using var tx = await db.WriteAsync(ct);
        var known = (await db.TrustedCertificates.Select(t => t.Thumbprint).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var certificate in certificates)
        {
            var thumbprint = CertificateAuthority.Thumbprint(certificate);
            if (!known.Add(thumbprint))
                continue;
            db.TrustedCertificates.Add(new TrustedCertificate
            {
                Pem = certificate.ExportCertificatePem(),
                Subject = Limit(certificate.Subject),
                Issuer = Limit(certificate.Issuer),
                Thumbprint = thumbprint,
                NotBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime()),
                NotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime()),
                AddedAt = now
            });
            audit.Record(actor, "trust.add", thumbprint[..16]);
            added++;
        }
        if (known.Count > MaxCertificates)
            throw new UserError("err.trust-many", MaxCertificates);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await LoadAsync(ct);
        return (added, certificates.Count - added);
    }

    public async Task<bool> RemoveAsync(long id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var entry = await db.TrustedCertificates.SingleOrDefaultAsync(t => t.Id == id, ct);
        if (entry is null)
            return false;
        db.TrustedCertificates.Remove(entry);
        audit.Record(actor, "trust.remove", entry.Thumbprint[..16]);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await LoadAsync(ct);
        return true;
    }

    private static string Limit(string value) => value.Length <= 1024 ? value : value[..1024];
}
