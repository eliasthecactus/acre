using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Acre.Data;

namespace Acre.Certificates;

/// <summary>What the HTTPS listener serves right now, as shown in the console.</summary>
public sealed record ActiveCertificate(string Subject, string Issuer, IReadOnlyList<string> Hosts, DateTimeOffset NotBefore,
    DateTimeOffset NotAfter, string Thumbprint, int ChainLength, CertificateSource? Source, bool FromFiles);

/// <summary>
/// The certificate the HTTPS listener presents. Kestrel asks for it on every handshake, so replacing it here takes effect
/// for new connections at once, without a restart.
/// </summary>
public sealed class TlsCertificateStore(IConfiguration configuration)
{
    private sealed record Current(CertificateBundle Bundle, SslStreamCertificateContext Context, ActiveCertificate Info);

    private volatile Current? current;

    /// <summary>Certificate files mounted into the container; when set they take precedence over the console.</summary>
    public string? FilePath { get; } = Configured(configuration, "Acre:TlsCertificatePath");
    public string? KeyFilePath { get; } = Configured(configuration, "Acre:TlsKeyPath");
    public bool FromFiles => FilePath is not null;

    public bool HasCertificate => current is not null;
    public X509Certificate2 Certificate => (current ?? throw NotReady()).Bundle.Certificate;
    public SslStreamCertificateContext Context => (current ?? throw NotReady()).Context;
    public ActiveCertificate? Active => current?.Info;

    public void Use(CertificateBundle bundle, CertificateSource? source)
    {
        var leaf = bundle.Certificate;
        var info = new ActiveCertificate(leaf.Subject, leaf.Issuer, CertificateAuthority.Hosts(leaf),
            new DateTimeOffset(leaf.NotBefore.ToUniversalTime()), new DateTimeOffset(leaf.NotAfter.ToUniversalTime()),
            CertificateAuthority.Thumbprint(leaf), bundle.Chain.Count + 1, source, FromFiles);
        // Offline: build the chain from what was stored, never by downloading intermediates during a handshake.
        var context = SslStreamCertificateContext.Create(leaf, bundle.Chain, offline: true);
        // The previous bundle stays referenced by connections in flight and is left to the garbage collector.
        current = new Current(bundle, context, info);
    }

    private static string? Configured(IConfiguration configuration, string key) =>
        string.IsNullOrWhiteSpace(configuration[key]) ? null : configuration[key];

    private static InvalidOperationException NotReady() => new("The HTTPS certificate has not been loaded yet.");
}
