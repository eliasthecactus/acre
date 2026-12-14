using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Certificates;

/// <summary>A pending signing request as shown in the console.</summary>
public sealed record PendingRequest(string Subject, IReadOnlyList<string> Hosts, DateTimeOffset CreatedAt);

/// <summary>
/// Manages the HTTPS certificate: a setup certificate before the public address is known, then a certificate from Acre's
/// own authority that renews itself, or a certificate the administrator uploads or has signed from a request.
/// Every change is applied to the running listener at once.
/// </summary>
public sealed class CertificateService(AcreDb db, SecretBox secrets, AuditLog audit, AlertService alerts,
    TlsCertificateStore store, TimeProvider time, ILogger<CertificateService> log)
{
    public const string AlertKey = "certificate:https";
    public const string Link = "/Admin/Certificate";
    private const string Automatic = "worker";
    internal static readonly TimeSpan WarnBefore = TimeSpan.FromDays(30);

    /// <summary>How long an alert about lost keys stays open, so the digest mails it and the dashboard shows it.</summary>
    internal static readonly TimeSpan KeyLossAlertFor = TimeSpan.FromDays(7);
    private static readonly string[] KeyLossAlerts = ["alert.certificate-unreadable", "alert.certificate-root-unreadable"];

    /// <summary>Set when <see cref="IssueAsync"/> had to replace a root whose key could not be decrypted.</summary>
    private Msg? rootProblem;

    /// <summary>Loads the certificate before the listener starts, creating one if there is none yet.</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        if (store.FromFiles)
        {
            store.Use(CertificateAuthority.Load(await File.ReadAllTextAsync(store.FilePath!, ct),
                await File.ReadAllTextAsync(store.KeyFilePath ?? throw new InvalidOperationException("Configure Acre__TlsKeyPath."), ct)), null);
            log.LogInformation("Serving the HTTPS certificate from the mounted files.");
        }
        await MaintainAsync(ct);
    }

    /// <summary>
    /// Renews Acre's own certificate when it nears expiry or no longer names the public address, raises an alert for an
    /// uploaded certificate that does, and loads the stored certificate if another process changed it.
    /// </summary>
    public async Task MaintainAsync(CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = time.GetUtcNow();
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        var host = CertificateAuthority.HostOf(settings?.BaseUrl);
        Msg? problem = null;
        if (!store.FromFiles)
        {
            var server = await Row(CertificateRole.Server, ct);
            var renew = server is null || (host is not null && server.Source == CertificateSource.Setup) ||
                        (server.Source == CertificateSource.Managed &&
                         (server.NotAfter - now < CertificateAuthority.RenewBefore || !HostsInclude(server, host)));
            CertificateBundle? opened = null;
            if (!renew && store.Active?.Thumbprint != server!.Thumbprint)
            {
                try { opened = Open(server); }
                catch (CryptographicException)
                {
                    log.LogError("The stored HTTPS certificate could not be decrypted; issuing a new one.");
                    problem = new Msg("alert.certificate-unreadable");
                    renew = true;
                }
            }
            if (renew)
            {
                var reason = server is null ? "created" : server.Source == CertificateSource.Setup ? "setup" : "renewed";
                opened = await IssueAsync(settings, host, now, ct);
                audit.Record(Automatic, "certificate.managed.renew", reason);
                // A new root outweighs a new certificate: devices must trust it before they accept Acre again.
                if (rootProblem is not null) problem = rootProblem;
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            server = await Row(CertificateRole.Server, ct);
            if (opened is not null) store.Use(opened, server!.Source);
        }
        else
            await tx.CommitAsync(ct);

        problem ??= rootProblem ?? Check(host, now);
        rootProblem = null;
        await using var alertTx = await db.WriteAsync(ct);
        // Lost keys are fixed by the time the next pass runs, yet the administrator still has to hear about them.
        if (problem is not null || !await KeyLossOpenAsync(now, ct))
            await alerts.SetAsync(AlertKey, problem, Link, ct);
        await db.SaveChangesAsync(ct);
        await alertTx.CommitAsync(ct);
    }

    /// <summary>Activates an uploaded certificate. Returns whether its chain is complete.</summary>
    public async Task<bool> UploadAsync(byte[] file, byte[]? keyFile, string? password, string actor, CancellationToken ct)
    {
        RequireConsole();
        var host = await HostAsync(ct);
        var imported = CertificateAuthority.Import(file, keyFile, password, null, host, time.GetUtcNow());
        await ActivateAsync(imported.Bundle, CertificateSource.Uploaded, "certificate.upload", actor, ct);
        return imported.ChainComplete;
    }

    /// <summary>Creates a key and a signing request for it. The key stays in Acre.</summary>
    public async Task CreateRequestAsync(string? hostsText, RequestKeyType type, string? organization, string? country,
        string actor, CancellationToken ct)
    {
        RequireConsole();
        var host = await HostAsync(ct);
        var hosts = CertificateAuthority.ParseHosts(hostsText);
        if (!hosts.Any(h => CertificateAuthority.Matches(h, host)))
            throw new UserError("err.cert-request-host", host);
        organization = AdminText(organization, 64);
        country = AdminText(country, 2)?.ToUpperInvariant();
        if (country is not null && (country.Length != 2 || !country.All(char.IsAsciiLetterUpper)))
            throw new UserError("err.cert-country");
        if (!Enum.IsDefined(type)) throw new UserError("err.cert-key-type");

        var (pem, key) = CertificateAuthority.CreateRequest(hosts, type, organization, country);
        using (key)
        {
            await using var tx = await db.WriteAsync(ct);
            if (await Row(CertificateRole.Request, ct) is not null) throw new UserError("err.cert-request-pending");
            db.Certificates.Add(new TlsCertificate
            {
                Role = CertificateRole.Request, Source = CertificateSource.Signed, Pem = pem,
                ProtectedKey = secrets.Protect(CertificateAuthority.KeyPem(key)), Subject = "CN=" + hosts[0],
                Hosts = string.Join(',', hosts), CreatedAt = time.GetUtcNow()
            });
            audit.Record(actor, "certificate.request.create", hosts[0]);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>Activates the certificate a certificate authority issued for the pending request. Returns whether its chain is complete.</summary>
    public async Task<bool> CompleteRequestAsync(byte[] file, string actor, CancellationToken ct)
    {
        RequireConsole();
        var host = await HostAsync(ct);
        var request = await db.Certificates.AsNoTracking().SingleOrDefaultAsync(c => c.Role == CertificateRole.Request, ct)
            ?? throw new UserError("err.cert-request-none");
        using var key = CertificateAuthority.LoadKey(secrets.Unprotect(request.ProtectedKey));
        var imported = CertificateAuthority.Import(file, null, null, key, host, time.GetUtcNow());
        await ActivateAsync(imported.Bundle, CertificateSource.Signed, "certificate.request.complete", actor, ct, removeRequest: true);
        return imported.ChainComplete;
    }

    public async Task<bool> DiscardRequestAsync(string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var request = await Row(CertificateRole.Request, ct);
        if (request is null) return false;
        db.Certificates.Remove(request);
        audit.Record(actor, "certificate.request.discard", request.Hosts.Split(',')[0]);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Switches back to a certificate from Acre's own authority.</summary>
    public async Task UseManagedAsync(string actor, CancellationToken ct)
    {
        if (actor != "operator") RequireConsole();
        CertificateBundle bundle;
        await using (var tx = await db.WriteAsync(ct))
        {
            var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
            bundle = await IssueAsync(settings, CertificateAuthority.HostOf(settings?.BaseUrl), time.GetUtcNow(), ct);
            audit.Record(actor, "certificate.managed.use", CertificateAuthority.Thumbprint(bundle.Certificate)[..16]);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        var server = await Row(CertificateRole.Server, ct);
        if (!store.FromFiles) store.Use(bundle, server!.Source);
        await MaintainAsync(ct);
    }

    public async Task<string?> RootPemAsync(CancellationToken ct) =>
        (await db.Certificates.AsNoTracking().SingleOrDefaultAsync(c => c.Role == CertificateRole.Root, ct))?.Pem;

    public async Task<string?> RequestPemAsync(CancellationToken ct) =>
        (await db.Certificates.AsNoTracking().SingleOrDefaultAsync(c => c.Role == CertificateRole.Request, ct))?.Pem;

    /// <summary>The certificate being served with its intermediates, without the key.</summary>
    public string? ServedChainPem() => store.HasCertificate
        ? CertificateAuthority.ToPem(store.Certificate, store.Context.IntermediateCertificates)
        : null;

    public async Task<PendingRequest?> PendingAsync(CancellationToken ct) =>
        await db.Certificates.AsNoTracking().Where(c => c.Role == CertificateRole.Request)
            .Select(c => new PendingRequest(c.Subject, c.Hosts.Split(',', StringSplitOptions.None), c.CreatedAt)).SingleOrDefaultAsync(ct);

    public async Task<(DateTimeOffset CreatedAt, DateTimeOffset NotAfter, string Host)?> RootAsync(CancellationToken ct)
    {
        var root = await db.Certificates.AsNoTracking().SingleOrDefaultAsync(c => c.Role == CertificateRole.Root, ct);
        return root is null ? null : (root.CreatedAt, root.NotAfter!.Value, root.Hosts);
    }

    private async Task ActivateAsync(CertificateBundle bundle, CertificateSource source, string action, string actor,
        CancellationToken ct, bool removeRequest = false)
    {
        await using (var tx = await db.WriteAsync(ct))
        {
            Store(await Row(CertificateRole.Server, ct), CertificateRole.Server, source, bundle);
            if (removeRequest && await Row(CertificateRole.Request, ct) is { } request)
                db.Certificates.Remove(request);
            audit.Record(actor, action, CertificateAuthority.Thumbprint(bundle.Certificate)[..16]);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        store.Use(bundle, source);
        await MaintainAsync(ct);
    }

    /// <summary>Issues a certificate from Acre's authority, or the setup certificate before there is a public address. Call with the write lock held.</summary>
    private async Task<CertificateBundle> IssueAsync(Settings? settings, string? host, DateTimeOffset now, CancellationToken ct)
    {
        var server = await Row(CertificateRole.Server, ct);
        if (host is null)
        {
            var setup = new CertificateBundle(CertificateAuthority.CreateSetup(CertificateAuthority.SetupHosts(), now), []);
            Store(server, CertificateRole.Server, CertificateSource.Setup, setup);
            return setup;
        }
        var rootRow = await Row(CertificateRole.Root, ct);
        X509Certificate2 root;
        if (rootRow is null || rootRow.Hosts != host || rootRow.NotAfter - now < CertificateAuthority.RenewBefore)
        {
            // The authority is constrained to the public host; a new host needs a new authority, trusted anew.
            root = CertificateAuthority.CreateRoot(host, settings?.BrandName ?? "Acre", now);
            Store(rootRow, CertificateRole.Root, CertificateSource.Managed, new CertificateBundle(root, []), host);
            audit.Record(Automatic, "certificate.root.create", host);
        }
        else
        {
            try { root = CertificateAuthority.Load(rootRow.Pem, secrets.Unprotect(rootRow.ProtectedKey)).Certificate; }
            catch (CryptographicException)
            {
                // The database came back without its key ring: the old root can sign nothing any more. Starting over
                // with a new root keeps Acre reachable; devices have to trust the new one.
                log.LogError("The key of Acre's root certificate could not be decrypted; creating a new root.");
                root = CertificateAuthority.CreateRoot(host, settings?.BrandName ?? "Acre", now);
                Store(rootRow, CertificateRole.Root, CertificateSource.Managed, new CertificateBundle(root, []), host);
                audit.Record(Automatic, "certificate.root.create", host);
                rootProblem = new Msg("alert.certificate-root-unreadable");
            }
        }
        using (root)
        {
            var issued = new CertificateBundle(CertificateAuthority.IssueServer(root, host, now),
                [X509CertificateLoader.LoadCertificate(root.RawData)]);
            Store(server, CertificateRole.Server, CertificateSource.Managed, issued);
            return issued;
        }
    }

    private void Store(TlsCertificate? row, CertificateRole role, CertificateSource source, CertificateBundle bundle, string? hosts = null)
    {
        if (row is null)
        {
            row = new TlsCertificate { Role = role };
            db.Certificates.Add(row);
        }
        var leaf = bundle.Certificate;
        row.Source = source;
        row.Pem = CertificateAuthority.ToPem(leaf, bundle.Chain);
        row.ProtectedKey = secrets.Protect(CertificateAuthority.KeyPem(leaf));
        row.Subject = leaf.Subject.Length <= 1024 ? leaf.Subject : leaf.Subject[..1024];
        row.Hosts = hosts ?? string.Join(',', CertificateAuthority.Hosts(leaf));
        row.Thumbprint = CertificateAuthority.Thumbprint(leaf);
        row.NotBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime());
        row.NotAfter = new DateTimeOffset(leaf.NotAfter.ToUniversalTime());
        row.CreatedAt = time.GetUtcNow();
    }

    /// <summary>A problem with the certificate being served that only the administrator can fix.</summary>
    private Msg? Check(string? host, DateTimeOffset now)
    {
        var active = store.Active;
        if (active is null || active.Source is CertificateSource.Setup or CertificateSource.Managed) return null;
        if (active.NotAfter <= now) return new Msg("alert.certificate-expired", active.NotAfter);
        if (host is not null && !CertificateAuthority.Covers(store.Certificate, host))
            return new Msg("alert.certificate-host", host);
        if (active.NotAfter - now <= WarnBefore) return new Msg("alert.certificate-expiring", active.NotAfter);
        return null;
    }

    private async Task<bool> KeyLossOpenAsync(DateTimeOffset now, CancellationToken ct)
    {
        var open = await db.Alerts.AsNoTracking().Where(a => a.Key == AlertKey && a.ClearedAt == null)
            .Select(a => new { a.Message, a.OpenedAt }).SingleOrDefaultAsync(ct);
        return open is not null && now - open.OpenedAt < KeyLossAlertFor &&
               Msg.TryDecode(open.Message, out var message) && KeyLossAlerts.Contains(message!.Key);
    }

    private static bool HostsInclude(TlsCertificate row, string? host) =>
        host is null || row.Hosts.Split(',').Any(h => CertificateAuthority.Matches(h, host));

    private CertificateBundle Open(TlsCertificate row) => CertificateAuthority.Load(row.Pem, secrets.Unprotect(row.ProtectedKey));

    private Task<TlsCertificate?> Row(CertificateRole role, CancellationToken ct) =>
        db.Certificates.SingleOrDefaultAsync(c => c.Role == role, ct);

    private async Task<string> HostAsync(CancellationToken ct) =>
        CertificateAuthority.HostOf(await db.Settings.AsNoTracking().Select(s => s.BaseUrl).SingleOrDefaultAsync(ct))
        ?? throw new UserError("err.cert-no-host");

    private void RequireConsole()
    {
        if (store.FromFiles) throw new UserError("err.cert-files");
    }

    private static string? AdminText(string? value, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (text?.Length > max) throw new UserError("err.cert-field-length", max);
        return text;
    }
}
