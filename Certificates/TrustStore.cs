using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Acre.Localization;

namespace Acre.Certificates;

/// <summary>
/// The certificate authorities uploaded under Settings, trusted for outgoing TLS (LDAPS, SMTP, Microsoft Graph) in addition
/// to the system trust store. Changes take effect for the next connection.
/// </summary>
public sealed class TrustStore
{
    private sealed record Anchors(X509Certificate2Collection Roots, X509Certificate2Collection Intermediates);

    private volatile Anchors current = new([], []);

    public void Load(IEnumerable<string> pems)
    {
        var roots = new X509Certificate2Collection();
        var intermediates = new X509Certificate2Collection();
        foreach (var pem in pems)
        {
            var certificate = X509Certificate2.CreateFromPem(pem);
            (SelfIssued(certificate) ? roots : intermediates).Add(certificate);
        }
        current = new Anchors(roots, intermediates);
    }

    /// <summary>
    /// The validation callback for outgoing connections: accepts what the system trusts, and otherwise a certificate whose
    /// chain ends at an uploaded authority. A wrong host name is never accepted.
    /// </summary>
    public bool Accepts(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
            return true;
        var anchors = current;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is null || anchors.Roots.Count == 0)
            return false;
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.AddRange(anchors.Roots);
        custom.ChainPolicy.ExtraStore.AddRange(anchors.Intermediates);
        if (chain is not null)
            foreach (var element in chain.ChainElements.Skip(1))
                custom.ChainPolicy.ExtraStore.Add(element.Certificate);
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        custom.ChainPolicy.DisableCertificateDownloads = true;
        return custom.Build(leaf);
    }

    /// <summary>Names what is wrong with a server certificate that was not accepted, so the fix is obvious.</summary>
    public static Msg? Problem(string host, X509Certificate? presented, SslPolicyErrors errors)
    {
        if (presented is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            return null;
        using var certificate = X509CertificateLoader.LoadCertificate(presented.GetRawCertData());
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            var names = CertificateAuthority.Hosts(certificate);
            return new Msg("tls.name", host, names.Count > 0 ? string.Join(", ", names) : certificate.Subject);
        }
        return new Msg("tls.untrusted", certificate.Issuer);
    }

    internal static bool SelfIssued(X509Certificate2 certificate) =>
        certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
}
