using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Acre.Certificates;

namespace Acre.Tests;

/// <summary>
/// A small LDAP server with real TLS: simple bind, StartTLS and search. It evaluates filters like Active Directory (nested groups in
/// one question, matching by byte value) and refuses to do anything before TLS, so tests notice when something is sent too early.
/// </summary>
internal sealed class FakeDirectory : IDisposable
{
    public sealed class Entry(string dn, params (string Name, object Value)[] values)
    {
        public string Dn = dn;
        public string? Password;
        public Dictionary<string, List<byte[]>> Values = values.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(v => v.Value as byte[] ?? Encoding.UTF8.GetBytes((string)v.Value)).ToList(), StringComparer.OrdinalIgnoreCase);
        public object this[string name] { set => Values[name] = [value as byte[] ?? Encoding.UTF8.GetBytes((string)value)]; }
    }

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private readonly bool startTls;
    public readonly TrustStore Trust = new();
    public readonly List<Entry> Entries = [];
    public readonly List<string> Binds = [];
    public string[] Hidden = [];
    public bool Down;
    public int Connections, PlainRequests;

    public FakeDirectory(bool startTls = false, string host = "localhost")
    {
        this.startTls = startTls;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var own = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        certificate = X509CertificateLoader.LoadPkcs12(own.Export(X509ContentType.Pfx), null);
        Trust.Load([own.ExportCertificatePem()]);
        listener.Start();
        _ = AcceptAsync();
    }

    public string Address => $"{(startTls ? "ldap" : "ldaps")}://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}";

    public void Dispose()
    {
        listener.Stop();
        certificate.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref Connections);
                _ = Task.Run(async () =>
                {
                    using (client)
                        try { if (!Down) await ServeAsync(client.GetStream()); }
                        catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or SocketException) { }
                });
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
    }

    private async Task<SslStream> SecureAsync(Stream stream)
    {
        var secure = new SslStream(stream);
        await secure.AuthenticateAsServerAsync(certificate);
        return secure;
    }

    private async Task ServeAsync(Stream stream)
    {
        var secure = !startTls;
        if (secure)
            stream = await SecureAsync(stream);
        var bound = false;
        while (await ReadAsync(stream) is { } message)
        {
            var reader = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
            var id = (int)reader.ReadInteger();
            var tag = reader.PeekTag();
            if (tag.TagValue == 23)
            {
                await stream.WriteAsync(Result(id, 24, 0));
                stream = await SecureAsync(stream);
                secure = true;
                continue;
            }
            if (!secure)
            {
                Interlocked.Increment(ref PlainRequests);
                return;
            }
            if (tag.TagValue == 0)
            {
                var bind = reader.ReadSequence(tag);
                bind.ReadInteger();
                var (name, password) = (Encoding.UTF8.GetString(bind.ReadOctetString()), Encoding.UTF8.GetString(bind.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0))));
                lock (Binds) Binds.Add(name);
                // As real servers do: no password means an anonymous visitor, and that is a success.
                bound = password.Length == 0 || Entries.Any(e => (Same(e.Dn, name) || Has(e, "userPrincipalName", name)) && e.Password == password);
                await stream.WriteAsync(Result(id, 1, bound ? 0 : 49));
            }
            else if (tag.TagValue == 3 && bound)
                {
                var search = reader.ReadSequence(tag);
                await SearchAsync(stream, id, search, paged: reader.HasData && message.AsSpan().IndexOf(PagedResults) >= 0);
            }
            else
                return;
        }
    }

    private async Task SearchAsync(Stream stream, int id, AsnReader search, bool paged)
    {
        var start = Encoding.UTF8.GetString(search.ReadOctetString());
        var exact = search.ReadEncodedValue().Span[^1] == 0;
        search.ReadEncodedValue();
        var limit = (int)search.ReadInteger();
        search.ReadInteger();
        search.ReadBoolean();
        var filter = search.ReadEncodedValue();
        var fields = new List<string>();
        for (var list = search.ReadSequence(); list.HasData;) fields.Add(Encoding.UTF8.GetString(list.ReadOctetString()));
        if (!Entries.Any(e => e.Dn.EndsWith(start, StringComparison.OrdinalIgnoreCase)))
        {
            await stream.WriteAsync(Result(id, 5, 32));
            return;
        }
        var found = Entries.Where(e => (exact ? Same(e.Dn, start) : e.Dn.EndsWith(start, StringComparison.OrdinalIgnoreCase)) && Matches(e, new AsnReader(filter, AsnEncodingRules.BER))).ToArray();
        foreach (var entry in limit > 0 ? found.Take(limit) : found)
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence())
            {
                writer.WriteInteger(id);
                using (writer.PushSequence(new Asn1Tag(TagClass.Application, 4)))
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(entry.Dn));
                    using (writer.PushSequence())
                        foreach (var (name, values) in entry.Values.Where(v => fields.Contains(v.Key, StringComparer.OrdinalIgnoreCase) && !Hidden.Contains(v.Key)))
                            using (writer.PushSequence())
                            {
                                writer.WriteOctetString(Encoding.UTF8.GetBytes(name));
                                using (writer.PushSetOf())
                                    foreach (var value in values) writer.WriteOctetString(value);
                            }
                }
            }
            await stream.WriteAsync(writer.Encode());
        }
        await stream.WriteAsync(Result(id, 5, limit > 0 && found.Length > limit ? 4 : 0, lastPage: paged));
    }

    private bool Matches(Entry entry, AsnReader filter)
    {
        var tag = filter.PeekTag();
        switch (tag.TagValue)
        {
            case 0 or 1:
                var results = new List<bool>();
                for (var parts = filter.ReadSetOf(tag); parts.HasData;) results.Add(Matches(entry, new AsnReader(parts.ReadEncodedValue(), AsnEncodingRules.BER)));
                return tag.TagValue == 0 ? results.All(r => r) : results.Any(r => r);
            case 3:
                var equal = filter.ReadSequence(tag);
                var name = Encoding.UTF8.GetString(equal.ReadOctetString());
                return Has(entry, name, equal.ReadOctetString());
            case 4:
                var like = filter.ReadSequence(tag);
                var attribute = Encoding.UTF8.GetString(like.ReadOctetString());
                var pieces = like.ReadSequence();
                var text = Encoding.UTF8.GetString(pieces.ReadOctetString(pieces.PeekTag()));
                return entry.Values.TryGetValue(attribute, out var all) && all.Any(v => Encoding.UTF8.GetString(v).Contains(text, StringComparison.OrdinalIgnoreCase));
            case 7:
                return entry.Values.ContainsKey(Encoding.UTF8.GetString(filter.ReadOctetString(tag)));
            case 9:
                var match = filter.ReadSequence(tag);
                string rule = "", type = "", value = "";
                while (match.HasData)
                {
                    var part = match.PeekTag();
                    var content = Encoding.UTF8.GetString(part.TagValue == 4 ? [] : match.ReadOctetString(part));
                    if (part.TagValue == 4) match.ReadEncodedValue();
                    else if (part.TagValue == 1) rule = content;
                    else if (part.TagValue == 2) type = content;
                    else value = content;
                }
                return rule == "1.2.840.113556.1.4.1941" && type == "member" && Contains(entry, value, []);
            default:
                throw new IOException("Unexpected filter");
        }
    }

    private bool Contains(Entry group, string dn, HashSet<string> seen) => seen.Add(group.Dn) && group.Values.TryGetValue("member", out var members) &&
        members.Select(Encoding.UTF8.GetString).Any(m => Same(m, dn) || (Entries.Find(e => Same(e.Dn, m)) is { } inner && Contains(inner, dn, seen)));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Has(Entry entry, string name, string value) => Has(entry, name, Encoding.UTF8.GetBytes(value));
    private static bool Has(Entry entry, string name, byte[] value) => entry.Values.TryGetValue(name, out var values) &&
        values.Any(v => v.AsSpan().SequenceEqual(value) || (!name.StartsWith("object", StringComparison.Ordinal) && Same(Encoding.UTF8.GetString(v), Encoding.UTF8.GetString(value))));

    private static ReadOnlySpan<byte> PagedResults => "1.2.840.113556.1.4.319"u8;

    /// <param name="lastPage">Answers a paged search: everything came on this page.</param>
    private static byte[] Result(int id, int operation, int code, bool lastPage = false)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, operation)))
            {
                writer.WriteEncodedValue([0x0a, 0x01, (byte)code]);
                writer.WriteOctetString([]);
                writer.WriteOctetString([]);
            }
            if (lastPage)
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
                using (writer.PushSequence())
                {
                    writer.WriteOctetString(PagedResults);
                    writer.WriteOctetString([0x30, 0x05, 0x02, 0x01, 0x00, 0x04, 0x00]);
                }
        }
        return writer.Encode();
    }

    private static async Task<byte[]?> ReadAsync(Stream stream)
    {
        var head = new byte[2];
        if (await stream.ReadAtLeastAsync(head, 2, throwOnEndOfStream: false) < 2)
            return null;
        var extra = head[1] < 0x80 ? [] : new byte[head[1] & 0x7f];
        await stream.ReadExactlyAsync(extra);
        var body = new byte[extra.Length == 0 ? head[1] : extra.Aggregate(0, (sum, b) => (sum << 8) | b)];
        await stream.ReadExactlyAsync(body);
        return [.. head, .. extra, .. body];
    }
}
