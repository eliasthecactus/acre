using System.Formats.Asn1;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Acre.Infrastructure;

namespace Acre.Certificates;

/// <summary>A certificate with its private key and the intermediates to send with it.</summary>
public sealed record CertificateBundle(X509Certificate2 Certificate, X509Certificate2Collection Chain) : IDisposable
{
    public void Dispose()
    {
        Certificate.Dispose();
        foreach (var item in Chain) item.Dispose();
    }
}

/// <summary>An accepted upload: the bundle plus whether its chain ends at a certificate authority the container knows.</summary>
public sealed record ImportedCertificate(CertificateBundle Bundle, bool ChainComplete);

public enum RequestKeyType { Rsa3072, Rsa2048, EcdsaP256 }

/// <summary>
/// Certificate operations without storage: Acre's own authority, signing requests and validation of uploads.
/// Failures the administrator can fix are <see cref="UserError"/>s.
/// </summary>
public static class CertificateAuthority
{
    public static readonly TimeSpan RootLifetime = TimeSpan.FromDays(3650);
    public static readonly TimeSpan ServerLifetime = TimeSpan.FromDays(397);
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    public const int MaxFileBytes = 128 * 1024;
    public const int MaxHosts = 20;
    private static readonly TimeSpan Backdate = TimeSpan.FromMinutes(5);
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string AnyUsage = "2.5.29.37.0";

    /// <summary>
    /// A self-signed authority valid only for <paramref name="host"/>: its name constraints stop it from vouching for any
    /// other site, so trusting it on devices is safe even if its key were ever exposed.
    /// </summary>
    public static X509Certificate2 CreateRoot(string host, string name, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName($"{Truncate(name, 40)} Acre Root ({host})");
        subject.AddOrganizationName("Acre");
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA384);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(NameConstraints(host));
        return request.CreateSelfSigned(now - Backdate, now + RootLifetime);
    }

    /// <summary>A server certificate for <paramref name="host"/> signed by Acre's authority, never outliving it.</summary>
    public static X509Certificate2 IssueServer(X509Certificate2 root, string host, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = ServerRequest(host, key);
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        var notAfter = Min(now + ServerLifetime, root.NotAfter);
        using var issued = request.Create(root, now - Backdate, notAfter, Serial());
        return issued.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// A self-signed certificate for the setup, before the public address is known. It covers localhost and the
    /// container name; after the setup Acre replaces it with one from its own authority.
    /// </summary>
    public static X509Certificate2 CreateSetup(IEnumerable<string> hosts, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var names = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var request = ServerRequest(names, key);
        return request.CreateSelfSigned(now - Backdate, now + ServerLifetime);
    }

    /// <summary>A signing request with a new key. Returns the PEM request and the key, which the caller stores.</summary>
    public static (string Pem, AsymmetricAlgorithm Key) CreateRequest(IReadOnlyList<string> hosts, RequestKeyType type,
        string? organization, string? country)
    {
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(hosts[0]);
        if (organization is not null) subject.AddOrganizationName(organization);
        if (country is not null) subject.AddCountryOrRegion(country);
        AsymmetricAlgorithm key = type == RequestKeyType.EcdsaP256
            ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
            : RSA.Create(type == RequestKeyType.Rsa2048 ? 2048 : 3072);
        var request = key is RSA rsa
            ? new CertificateRequest(subject.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest(subject.Build(), (ECDsa)key, HashAlgorithmName.SHA256);
        AddServerExtensions(request, hosts, key is RSA);
        return (request.CreateSigningRequestPem(), key);
    }

    /// <summary>
    /// Reads an uploaded certificate in any common format: PEM (with or without key), DER, PKCS#7 or PKCS#12. With a
    /// <paramref name="requestKey"/> it completes a signing request instead and the upload must not contain a key.
    /// </summary>
    public static ImportedCertificate Import(byte[] file, byte[]? keyFile, string? password, AsymmetricAlgorithm? requestKey,
        string host, DateTimeOffset now)
    {
        if (file.Length == 0) throw new UserError("err.cert-missing");
        if (file.Length > MaxFileBytes || keyFile?.Length > MaxFileBytes) throw new UserError("err.cert-size", MaxFileBytes / 1024);
        var certificates = new X509Certificate2Collection();
        AsymmetricAlgorithm? key = null;
        try
        {
            var text = AsText(file);
            var keyText = keyFile is null ? null : AsText(keyFile) ?? throw new UserError("err.cert-key-format");
            if (text is not null)
            {
                certificates.ImportFromPem(text);
                if (keyText is not null) certificates.ImportFromPem(keyText);
                key = ReadKey(keyText ?? text, password, certificates);
            }
            else
            {
                if (keyText is not null)
                {
                    certificates.AddRange(ReadBinary(file, password));
                    key = ReadKey(keyText, password, certificates);
                }
                else
                    certificates.AddRange(ReadBinary(file, password));
            }
            if (certificates.Count == 0) throw new UserError("err.cert-format");

            X509Certificate2 leaf;
            if (requestKey is not null)
            {
                if (key is not null || certificates.Any(c => c.HasPrivateKey)) throw new UserError("err.cert-request-key");
                leaf = certificates.FirstOrDefault(c => SamePublicKey(c, requestKey)) ?? throw new UserError("err.cert-request-mismatch");
                leaf = Attach(leaf, requestKey);
            }
            else if (key is not null)
            {
                var match = certificates.FirstOrDefault(c => SamePublicKey(c, key)) ?? throw new UserError("err.cert-key-mismatch");
                leaf = Attach(match, key);
            }
            else
            {
                var withKey = certificates.Where(c => c.HasPrivateKey).ToList();
                if (withKey.Count == 0) throw new UserError("err.cert-key-missing");
                if (withKey.Count > 1) throw new UserError("err.cert-ambiguous");
                leaf = Attach(withKey[0], ExportKey(withKey[0]));
            }
            Validate(leaf, host, now);
            var (chain, complete) = BuildChain(leaf, certificates);
            return new ImportedCertificate(new CertificateBundle(leaf, chain), complete);
        }
        catch (CryptographicException)
        {
            throw new UserError("err.cert-format");
        }
        finally
        {
            foreach (var item in certificates) item.Dispose();
            if (!ReferenceEquals(key, requestKey)) key?.Dispose();
        }
    }

    /// <summary>Checks that a certificate can serve <paramref name="host"/> over HTTPS today.</summary>
    public static void Validate(X509Certificate2 certificate, string host, DateTimeOffset now)
    {
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority))
            throw new UserError("err.cert-is-ca");
        if (certificate.NotBefore.ToUniversalTime() > now.UtcDateTime + Backdate)
            throw new UserError("err.cert-not-yet-valid", new DateTimeOffset(certificate.NotBefore.ToUniversalTime()));
        if (certificate.NotAfter.ToUniversalTime() <= now.UtcDateTime.AddDays(1))
            throw new UserError("err.cert-expired", new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
        using (var rsa = certificate.GetRSAPublicKey())
            if (rsa is not null && rsa.KeySize < 2048) throw new UserError("err.cert-weak-key");
        using (var ec = certificate.GetECDsaPublicKey())
            if (ec is not null && ec.KeySize < 256) throw new UserError("err.cert-weak-key");
        if (certificate.GetRSAPublicKey() is null && certificate.GetECDsaPublicKey() is null)
            throw new UserError("err.cert-key-type");
        var usages = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (usages is not null && !usages.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is ServerAuth or AnyUsage))
            throw new UserError("err.cert-usage");
        var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
        if (keyUsage is not null && (keyUsage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment)) == 0)
            throw new UserError("err.cert-usage");
        if (!Covers(certificate, host))
            throw new UserError("err.cert-host", host, string.Join(", ", Hosts(certificate)));
    }

    /// <summary>Host names and addresses in the subject alternative names.</summary>
    public static IReadOnlyList<string> Hosts(X509Certificate2 certificate)
    {
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
        if (names is null) return [];
        return names.EnumerateDnsNames().Concat(names.EnumerateIPAddresses().Select(a => a.ToString())).ToList();
    }

    /// <summary>Whether the certificate names <paramref name="host"/>, allowing one wildcard label as browsers do.</summary>
    public static bool Covers(X509Certificate2 certificate, string host)
    {
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
        if (names is null) return false;
        if (IPAddress.TryParse(host, out var address))
            return names.EnumerateIPAddresses().Any(a => a.Equals(address));
        return names.EnumerateDnsNames().Any(name => Matches(name, host));
    }

    internal static bool Matches(string pattern, string host)
    {
        if (string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase)) return true;
        if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return false;
        var dot = host.IndexOf('.');
        return dot > 0 && string.Equals(pattern[1..], host[dot..], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The host of a public address, lowercase, without brackets for IPv6.</summary>
    public static string? HostOf(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.IdnHost.Trim('[', ']').ToLowerInvariant() : null;

    /// <summary>Parses a list of host names or addresses for a signing request, one per line or separated by commas.</summary>
    public static IReadOnlyList<string> ParseHosts(string? value)
    {
        var hosts = (value ?? "").Split([',', '\n', '\r', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (hosts.Count == 0) throw new UserError("err.cert-hosts-missing");
        if (hosts.Count > MaxHosts) throw new UserError("err.cert-hosts-many", MaxHosts);
        foreach (var host in hosts)
            if (!IsHost(host)) throw new UserError("err.cert-host-invalid", host);
        return hosts;
    }

    internal static bool IsHost(string value)
    {
        if (IPAddress.TryParse(value, out _)) return true;
        var name = value.StartsWith("*.", StringComparison.Ordinal) ? value[2..] : value;
        return name.Length is > 0 and <= 253 && Uri.CheckHostName(name) == UriHostNameType.Dns &&
               name.Split('.').All(l => l.Length is > 0 and <= 63 && !l.StartsWith('-') && !l.EndsWith('-') &&
                                        l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    public static string Thumbprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public static string ToPem(X509Certificate2 certificate, IEnumerable<X509Certificate2>? chain = null)
    {
        var text = new StringBuilder(certificate.ExportCertificatePem()).Append('\n');
        foreach (var item in chain ?? []) text.Append(item.ExportCertificatePem()).Append('\n');
        return text.ToString();
    }

    /// <summary>The private key as PKCS#8 PEM, for protected storage.</summary>
    public static string KeyPem(AsymmetricAlgorithm key) => key switch
    {
        RSA rsa => rsa.ExportPkcs8PrivateKeyPem(),
        ECDsa ec => ec.ExportPkcs8PrivateKeyPem(),
        _ => throw new UserError("err.cert-key-type")
    };

    public static string KeyPem(X509Certificate2 certificate)
    {
        using var key = ExportKey(certificate);
        return KeyPem(key);
    }

    /// <summary>Loads a stored certificate chain and its key.</summary>
    public static CertificateBundle Load(string pem, string keyPem)
    {
        var all = new X509Certificate2Collection();
        all.ImportFromPem(pem);
        if (all.Count == 0) throw new CryptographicException("No certificate in the stored chain.");
        var leaf = X509Certificate2.CreateFromPem(all[0].ExportCertificatePem(), keyPem);
        if (OperatingSystem.IsWindows())
        {
            // SChannel needs a persisted key; the other platforms use the ephemeral key directly.
            using var ephemeral = leaf;
            leaf = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
        }
        var chain = new X509Certificate2Collection();
        for (var i = 1; i < all.Count; i++) chain.Add(all[i]);
        all[0].Dispose();
        return new CertificateBundle(leaf, chain);
    }

    public static AsymmetricAlgorithm LoadKey(string keyPem)
    {
        // Stored keys are PKCS#8: its algorithm identifier says which type to import into.
        var info = Pkcs8PrivateKeyInfo.Decode(PemEncoding.TryFind(keyPem, out var fields)
            ? Convert.FromBase64String(keyPem[fields.Base64Data])
            : throw new CryptographicException("No PEM key found."), out _, skipCopy: true);
        AsymmetricAlgorithm key = info.AlgorithmId.Value == "1.2.840.10045.2.1" ? ECDsa.Create() : RSA.Create();
        key.ImportFromPem(keyPem);
        return key;
    }

    private static CertificateRequest ServerRequest(string host, ECDsa key) => ServerRequest([host], key);

    private static CertificateRequest ServerRequest(IReadOnlyList<string> hosts, ECDsa key)
    {
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(hosts[0]);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        AddServerExtensions(request, hosts, rsa: false);
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request;
    }

    private static void AddServerExtensions(CertificateRequest request, IReadOnlyList<string> hosts, bool rsa)
    {
        var names = new SubjectAlternativeNameBuilder();
        foreach (var host in hosts)
        {
            if (IPAddress.TryParse(host, out var address)) names.AddIpAddress(address);
            else names.AddDnsName(host);
        }
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            rsa ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuth)], false));
        request.CertificateExtensions.Add(names.Build());
    }

    /// <summary>
    /// RFC 5280 name constraints for the root: permits only <paramref name="host"/> (and names below it) and excludes
    /// every IP address, or permits exactly the one address when the public address is an IP.
    /// </summary>
    internal static X509Extension NameConstraints(string host)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (writer.PushSequence())
            {
                if (IPAddress.TryParse(host, out var address))
                {
                    var bytes = address.GetAddressBytes();
                    writer.WriteOctetString([.. bytes, .. Enumerable.Repeat((byte)0xFF, bytes.Length)], new Asn1Tag(TagClass.ContextSpecific, 7));
                }
                else
                    writer.WriteCharacterString(UniversalTagNumber.IA5String, host, new Asn1Tag(TagClass.ContextSpecific, 2));
            }
            if (!IPAddress.TryParse(host, out _))
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
                {
                    foreach (var length in new[] { 4, 16 })
                        using (writer.PushSequence())
                            writer.WriteOctetString(new byte[length * 2], new Asn1Tag(TagClass.ContextSpecific, 7));
                }
            }
        }
        return new X509Extension("2.5.29.30", writer.Encode(), critical: true);
    }

    private static (X509Certificate2Collection Chain, bool Complete) BuildChain(X509Certificate2 leaf, X509Certificate2Collection provided)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority | X509VerificationFlags.IgnoreNotTimeValid;
        foreach (var item in provided)
            if (!item.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span))
                chain.ChainPolicy.ExtraStore.Add(item);
        chain.Build(leaf);
        var elements = chain.ChainElements.Select(e => e.Certificate).ToList();
        var last = elements[^1];
        var rooted = last.SubjectName.RawData.AsSpan().SequenceEqual(last.IssuerName.RawData);
        var result = new X509Certificate2Collection();
        // Send the intermediates, not the leaf or the self-signed root the client must already trust.
        for (var i = 1; i < elements.Count; i++)
            if (!(rooted && i == elements.Count - 1))
                result.Add(X509CertificateLoader.LoadCertificate(elements[i].RawData));
        // A missing root is normal: clients trust it on their own. A missing issuer of the leaf is not.
        return (result, rooted || elements.Count > 1);
    }

    /// <summary>Reads public certificates (PEM with one or more blocks, DER or P7B) and refuses anything with a private key.</summary>
    public static X509Certificate2Collection ReadPublic(byte[] file)
    {
        if (file.Length == 0) throw new UserError("err.cert-missing");
        if (file.Length > MaxFileBytes) throw new UserError("err.cert-size", MaxFileBytes / 1024);
        var certificates = new X509Certificate2Collection();
        try
        {
            if (AsText(file) is { } text)
            {
                if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) throw new UserError("err.trust-private-key");
                certificates.ImportFromPem(text);
            }
            else
                certificates.AddRange(ReadBinary(file, null));
        }
        catch (CryptographicException)
        {
            throw new UserError("err.cert-format");
        }
        if (certificates.Count == 0) throw new UserError("err.cert-format");
        if (certificates.Any(c => c.HasPrivateKey)) throw new UserError("err.trust-private-key");
        return certificates;
    }

    private static X509Certificate2Collection ReadBinary(byte[] file, string? password)
    {
        try { return [X509CertificateLoader.LoadCertificate(file)]; }
        catch (CryptographicException) { }
        try
        {
            var cms = new SignedCms();
            cms.Decode(file);
            var copy = new X509Certificate2Collection();
            foreach (var item in cms.Certificates) copy.Add(item);
            if (copy.Count > 0) return copy;
        }
        catch (CryptographicException) { }
        try
        {
            return X509CertificateLoader.LoadPkcs12Collection(file, password, X509KeyStorageFlags.Exportable,
                new Pkcs12LoaderLimits { PreserveStorageProvider = false });
        }
        catch (CryptographicException)
        {
            throw new UserError(string.IsNullOrEmpty(password) ? "err.cert-format" : "err.cert-password");
        }
    }

    private static AsymmetricAlgorithm? ReadKey(string text, string? password, X509Certificate2Collection certificates)
    {
        var index = text.IndexOf("PRIVATE KEY-----", StringComparison.Ordinal);
        if (index < 0) return null;
        var encrypted = text.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
        if (encrypted && string.IsNullOrEmpty(password)) throw new UserError("err.cert-password");
        var useRsa = certificates.Count == 0 || certificates.Any(c => c.GetRSAPublicKey() is not null);
        foreach (var rsa in new[] { useRsa, !useRsa })
        {
            AsymmetricAlgorithm key = rsa ? RSA.Create() : ECDsa.Create();
            try
            {
                switch (key)
                {
                    case RSA r when encrypted: r.ImportFromEncryptedPem(text, password); break;
                    case RSA r: r.ImportFromPem(text); break;
                    case ECDsa e when encrypted: e.ImportFromEncryptedPem(text, password); break;
                    case ECDsa e: e.ImportFromPem(text); break;
                }
                return key;
            }
            catch (ArgumentException)
            {
                // Not a key of this algorithm; try the other one.
                key.Dispose();
            }
            catch (CryptographicException)
            {
                key.Dispose();
                if (encrypted) throw new UserError("err.cert-password");
            }
        }
        throw new UserError("err.cert-key-format");
    }

    private static AsymmetricAlgorithm ExportKey(X509Certificate2 certificate) =>
        (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey() ?? throw new UserError("err.cert-key-type");

    private static X509Certificate2 Attach(X509Certificate2 certificate, AsymmetricAlgorithm key)
    {
        using var copy = X509CertificateLoader.LoadCertificate(certificate.RawData);
        return key switch
        {
            RSA rsa => copy.CopyWithPrivateKey(rsa),
            ECDsa ec => copy.CopyWithPrivateKey(ec),
            _ => throw new UserError("err.cert-key-type")
        };
    }

    private static bool SamePublicKey(X509Certificate2 certificate, AsymmetricAlgorithm key) =>
        certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo());

    private static string? AsText(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        // Files glued together with cat often lack the line break between two PEM blocks.
        return text.Contains("-----BEGIN ", StringComparison.Ordinal)
            ? text.Replace("-----BEGIN ", "\n-----BEGIN ", StringComparison.Ordinal)
            : null;
    }

    private static byte[] Serial()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        return serial;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTime b)
    {
        var other = new DateTimeOffset(b.ToUniversalTime());
        return a < other ? a : other;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>Names for the setup certificate: localhost, the container host name and its addresses.</summary>
    public static IReadOnlyList<string> SetupHosts()
    {
        var hosts = new List<string> { "localhost" };
        var machine = Environment.MachineName.ToLowerInvariant();
        if (IsHost(machine)) hosts.Add(machine);
        try
        {
            hosts.AddRange(Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal)
                .Select(a => a.ToString()));
        }
        catch (SocketException) { }
        hosts.Add("127.0.0.1");
        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxHosts).ToList();
    }
}
