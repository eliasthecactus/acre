using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Acre.Certificates;
using Acre.Infrastructure;
using Xunit;

namespace Acre.Tests;

public sealed class CertificateTests
{
    private const string Host = "acre.example.test";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void Own_authority_issues_a_constrained_chain_for_the_host()
    {
        using var root = CertificateAuthority.CreateRoot(Host, "Contoso", Now);
        using var leaf = CertificateAuthority.IssueServer(root, Host, Now);

        Assert.True(leaf.HasPrivateKey);
        Assert.True(CertificateAuthority.Covers(leaf, Host));
        Assert.Contains(root.Extensions, e => e.Oid?.Value == "2.5.29.30" && e.Critical);
        Assert.True(leaf.NotAfter <= root.NotAfter);
        Assert.True(Trusted(leaf, root));
        CertificateAuthority.Validate(leaf, Host, Now);
    }

    [Fact]
    public void Own_authority_cannot_vouch_for_another_host()
    {
        using var root = CertificateAuthority.CreateRoot(Host, "Contoso", Now);
        using var other = CertificateAuthority.IssueServer(root, "bank.example.com", Now);
        Assert.False(Trusted(other, root));
    }

    [Fact]
    public void Setup_certificate_covers_localhost()
    {
        using var setup = CertificateAuthority.CreateSetup(["localhost", "127.0.0.1"], Now);
        Assert.True(CertificateAuthority.Covers(setup, "localhost"));
        Assert.True(CertificateAuthority.Covers(setup, "127.0.0.1"));
    }

    [Fact]
    public void Pkcs12_with_chain_imports_complete()
    {
        using var ca = TestCa();
        using var leaf = Issue(ca, Host);
        var collection = new X509Certificate2Collection { leaf, X509CertificateLoader.LoadCertificate(ca.RawData) };
        var pfx = collection.Export(X509ContentType.Pkcs12, "secret")!;

        var imported = CertificateAuthority.Import(pfx, null, "secret", null, Host, Now);
        using var bundle = imported.Bundle;
        Assert.True(bundle.Certificate.HasPrivateKey);
        Assert.True(imported.ChainComplete);
        Assert.Equal(leaf.Thumbprint, bundle.Certificate.Thumbprint);
    }

    [Fact]
    public void Intermediate_without_root_is_complete()
    {
        using var root = TestCa();
        using var intermediate = Intermediate(root);
        using var leaf = Issue(intermediate, Host);
        var collection = new X509Certificate2Collection { leaf, X509CertificateLoader.LoadCertificate(intermediate.RawData) };
        var pfx = collection.Export(X509ContentType.Pkcs12, "secret")!;

        var imported = CertificateAuthority.Import(pfx, null, "secret", null, Host, Now);
        using var bundle = imported.Bundle;
        Assert.True(imported.ChainComplete);
        Assert.Equal(intermediate.Thumbprint, Assert.Single(bundle.Chain).Thumbprint);
    }

    [Fact]
    public void Pem_with_separate_key_imports_and_reports_a_missing_issuer()
    {
        using var ca = TestCa();
        using var leaf = Issue(ca, Host);
        var cert = Encoding.ASCII.GetBytes(leaf.ExportCertificatePem());
        var key = Encoding.ASCII.GetBytes(CertificateAuthority.KeyPem(leaf));

        var imported = CertificateAuthority.Import(cert, key, null, null, Host, Now);
        using var bundle = imported.Bundle;
        Assert.True(bundle.Certificate.HasPrivateKey);
        Assert.False(imported.ChainComplete);
    }

    [Fact]
    public void Wildcard_certificates_cover_one_label()
    {
        using var ca = TestCa();
        using var leaf = Issue(ca, "*.example.test");
        Assert.True(CertificateAuthority.Covers(leaf, Host));
        Assert.False(CertificateAuthority.Covers(leaf, "deep.acre.example.test"));
        Assert.False(CertificateAuthority.Covers(leaf, "example.test"));
    }

    [Theory]
    [InlineData(RequestKeyType.Rsa3072)]
    [InlineData(RequestKeyType.Rsa2048)]
    [InlineData(RequestKeyType.EcdsaP256)]
    public void Signing_request_round_trip(RequestKeyType type)
    {
        var (pem, created) = CertificateAuthority.CreateRequest([Host, "acre"], type, "Contoso", "CH");
        // The key goes through storage as PEM, as it does between creating and completing the request.
        using (created)
        using (var key = CertificateAuthority.LoadKey(CertificateAuthority.KeyPem(created)))
        {
            var request = CertificateRequest.LoadSigningRequestPem(pem, HashAlgorithmName.SHA256,
                CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
            Assert.Contains("CN=" + Host, request.SubjectName.Name);
            using var ca = TestCa();
            using var caKey = ca.GetRSAPrivateKey()!;
            using var issued = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
                Now.AddMinutes(-1), Now.AddDays(90), RandomNumberGenerator.GetBytes(8));
            var file = Encoding.ASCII.GetBytes(issued.ExportCertificatePem() + ca.ExportCertificatePem());

            var imported = CertificateAuthority.Import(file, null, null, key, Host, Now);
            using var bundle = imported.Bundle;
            Assert.True(bundle.Certificate.HasPrivateKey);
            Assert.True(imported.ChainComplete);

            using var stranger = Issue(ca, Host);
            AssertRejected("err.cert-request-mismatch", () => CertificateAuthority.Import(
                Encoding.ASCII.GetBytes(stranger.ExportCertificatePem()), null, null, key, Host, Now));
        }
    }

    [Fact]
    public void Stored_bundles_load_with_their_key()
    {
        using var root = CertificateAuthority.CreateRoot(Host, "Contoso", Now);
        using var leaf = CertificateAuthority.IssueServer(root, Host, Now);
        using var loaded = CertificateAuthority.Load(CertificateAuthority.ToPem(leaf, [root]), CertificateAuthority.KeyPem(leaf));
        Assert.True(loaded.Certificate.HasPrivateKey);
        Assert.Single(loaded.Chain);
    }

    [Fact]
    public void Unusable_uploads_are_rejected()
    {
        using var ca = TestCa();
        using var leaf = Issue(ca, Host);
        var pem = Encoding.ASCII.GetBytes(leaf.ExportCertificatePem());
        var pfx = leaf.Export(X509ContentType.Pkcs12, "secret");

        AssertRejected("err.cert-host", () => CertificateAuthority.Import(pfx, null, "secret", null, "other.example.test", Now));
        AssertRejected("err.cert-expired", () => CertificateAuthority.Import(pfx, null, "secret", null, Host, Now.AddYears(2)));
        AssertRejected("err.cert-password", () => CertificateAuthority.Import(pfx, null, "wrong", null, Host, Now));
        AssertRejected("err.cert-key-missing", () => CertificateAuthority.Import(pem, null, null, null, Host, Now));
        using var otherKey = RSA.Create(2048);
        AssertRejected("err.cert-key-mismatch", () => CertificateAuthority.Import(pem,
            Encoding.ASCII.GetBytes(otherKey.ExportPkcs8PrivateKeyPem()), null, null, Host, Now));
        AssertRejected("err.cert-is-ca", () => CertificateAuthority.Import(ca.Export(X509ContentType.Pkcs12, "x"), null, "x", null, Host, Now));
        AssertRejected("err.cert-format", () => CertificateAuthority.Import("not a certificate"u8.ToArray(), null, null, null, Host, Now));
    }

    [Theory]
    [InlineData("acre.example.test\n*.example.test 10.0.0.5", 3)]
    [InlineData("ACRE.example.test, acre.example.test", 1)]
    public void Request_hosts_parse(string input, int count) =>
        Assert.Equal(count, CertificateAuthority.ParseHosts(input).Count);

    [Theory]
    [InlineData("bad host!")]
    [InlineData("-leading.example.test")]
    [InlineData("*.*.example.test")]
    public void Invalid_request_hosts_are_rejected(string input) =>
        AssertRejected("err.cert-host-invalid", () => CertificateAuthority.ParseHosts(input));

    [Theory]
    [InlineData("https://acre.example.test", "acre.example.test")]
    [InlineData("https://ACRE.example.test:8443/", "acre.example.test")]
    [InlineData("https://[fd00::5]/", "fd00::5")]
    public void Host_of_public_address(string url, string host) => Assert.Equal(host, CertificateAuthority.HostOf(url));

    private static bool Trusted(X509Certificate2 leaf, X509Certificate2 root)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(leaf);
    }

    private static X509Certificate2 TestCa()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test Issuing CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(5));
    }

    private static X509Certificate2 Intermediate(X509Certificate2 root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test Intermediate CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var issued = request.Create(root, Now.AddDays(-1), Now.AddYears(3), RandomNumberGenerator.GetBytes(8));
        return issued.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = request.Create(ca, Now.AddMinutes(-1), Now.AddDays(365), RandomNumberGenerator.GetBytes(8));
        return issued.CopyWithPrivateKey(key);
    }

    private static void AssertRejected(string key, Action act)
    {
        var error = Assert.Throws<UserError>(act);
        Assert.Equal(key, error.Text.Key);
    }
}
