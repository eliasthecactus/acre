using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Acre.Certificates;
using Acre.Infrastructure;
using Xunit;

namespace Acre.Tests;

public sealed class TrustStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void Uploaded_root_makes_its_server_certificates_trusted()
    {
        using var root = Authority("CN=Corp Root CA", null);
        using var intermediate = Authority("CN=Corp Issuing CA", root);
        using var server = Server("smtp.corp.test", intermediate);
        var store = new TrustStore();

        Assert.False(store.Accepts(server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        store.Load([root.ExportCertificatePem(), intermediate.ExportCertificatePem()]);
        Assert.True(store.Accepts(server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        // The host name is never overridden.
        Assert.False(store.Accepts(server, null, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.True(store.Accepts(server, null, SslPolicyErrors.None));
    }

    [Fact]
    public void Intermediate_sent_by_the_server_completes_the_chain()
    {
        using var root = Authority("CN=Corp Root CA", null);
        using var intermediate = Authority("CN=Corp Issuing CA", root);
        using var server = Server("ldap.corp.test", intermediate);
        using var presented = new X509Chain();
        presented.ChainPolicy.ExtraStore.Add(intermediate);
        presented.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        presented.Build(server);
        var store = new TrustStore();
        store.Load([root.ExportCertificatePem()]);
        Assert.True(store.Accepts(server, presented, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Another_root_does_not_help()
    {
        using var root = Authority("CN=Corp Root CA", null);
        using var other = Authority("CN=Other Root CA", null);
        using var server = Server("smtp.corp.test", root);
        var store = new TrustStore();
        store.Load([other.ExportCertificatePem()]);
        Assert.False(store.Accepts(server, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Public_reader_refuses_private_keys()
    {
        using var root = Authority("CN=Corp Root CA", null);
        var pem = root.ExportCertificatePem() + root.GetECDsaPrivateKey()!.ExportPkcs8PrivateKeyPem();
        var error = Assert.Throws<UserError>(() => CertificateAuthority.ReadPublic(Encoding.ASCII.GetBytes(pem)));
        Assert.Equal("err.trust-private-key", error.Text.Key);
        Assert.Single(CertificateAuthority.ReadPublic(root.RawData));
    }

    private static X509Certificate2 Authority(string name, X509Certificate2? issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
            return request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(5));
        using var issued = request.Create(issuer, Now.AddDays(-1), Now.AddYears(3), RandomNumberGenerator.GetBytes(8));
        return issued.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 Server(string host, X509Certificate2 issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = request.Create(issuer, Now.AddMinutes(-5), Now.AddDays(90), RandomNumberGenerator.GetBytes(8));
        return issued.CopyWithPrivateKey(key);
    }
}
