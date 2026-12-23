using System.Buffers.Binary;
using System.Security.Cryptography;
using Acre.Reviews;
using Acre.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Acre.Pages.Review;

/// <summary>
/// The owner portal's browser session: the packet and the link it was opened with, protected and limited to 30 minutes
/// and the /Review path. The mail link itself is exchanged once and never kept in the address bar.
/// </summary>
public sealed class ReviewSession(IDataProtectionProvider protection, TimeProvider time)
{
    public const string CleanPath = "/Review";
    private const string CookieName = "__Secure-acre-review";
    private const int Size = 24;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly IDataProtector protector = protection.CreateProtector("Acre.ReviewSession.v2");

    internal ReviewCredential? Read(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var value) || value.Length > 512)
            return null;
        try
        {
            var payload = protector.Unprotect(WebEncoders.Base64UrlDecode(value));
            if (payload.Length != Size || BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(16)) <= time.GetUtcNow().UtcTicks)
                return null;
            var packetId = BinaryPrimitives.ReadInt64LittleEndian(payload);
            var credentialId = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(8));
            return packetId > 0 && credentialId != 0 ? new ReviewCredential(packetId, credentialId) : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    internal void Write(HttpResponse response, ReviewCredential credential)
    {
        var payload = new byte[Size];
        BinaryPrimitives.WriteInt64LittleEndian(payload, credential.PacketId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), credential.CredentialId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(16), time.GetUtcNow().Add(Lifetime).UtcTicks);
        var options = Cookie();
        options.MaxAge = Lifetime;
        response.Cookies.Append(CookieName, WebEncoders.Base64UrlEncode(protector.Protect(payload)), options);
    }

    internal void Clear(HttpResponse response) => response.Cookies.Delete(CookieName, Cookie());

    /// <summary>The overview at the pages of open reviews the owner was on.</summary>
    internal static string Overview(int page, int size, int? saved = null, int? skipped = null, int accountPage = 1)
    {
        var query = new Dictionary<string, string?>();
        void Add(string key, int? value) { if (value is { } number) query[key] = number.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        Add("saved", saved);
        Add("skipped", skipped);
        Add("p", page > 1 ? page : null);
        Add("a", accountPage > 1 ? accountPage : null);
        Add("size", Pager.Normalize(size) != Pager.DefaultSize ? size : null);
        return QueryHelpers.AddQueryString(CleanPath, query);
    }

    private static CookieOptions Cookie() => new()
    {
        Path = CleanPath, Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, IsEssential = true
    };

    /// <summary>Parses "reviewId:version" pairs from the portal's checkboxes; malformed entries are ignored.</summary>
    internal static (long ReviewId, int Version)[] Parse(IEnumerable<string>? items) => (items ?? [])
        .Select(i => i.Split(':')).Where(p => p.Length == 2 && long.TryParse(p[0], out var id) && id > 0 && int.TryParse(p[1], out var v) && v > 0)
        .Select(p => (long.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)))
        .Distinct().ToArray();
}
