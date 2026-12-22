using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Acre.SingleSignOn;

/// <summary>
/// One sign-in on its way through a provider. It waits in an encrypted cookie, so an answer only counts in the browser that
/// asked, once, and within 15 minutes.
/// </summary>
public sealed record SignInTicket(long ProviderId, string State, string Nonce, string Verifier, string? ReturnUrl)
{
    public string Challenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public static SignInTicket Create(long provider, string? returnUrl) => new(provider, Random(), Random(), Random(), returnUrl);

    private static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}

public sealed class SignInTickets(IDataProtectionProvider protection)
{
    private const string Cookie = "__Host-acre-sso";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector("Acre.SignInTicket").ToTimeLimitedDataProtector();

    // Lax: the answer arrives as a navigation from the provider's site.
    private static CookieOptions Options => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true };

    public void Store(HttpContext context, SignInTicket ticket)
    {
        var options = Options;
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(Cookie, protector.Protect(JsonSerializer.Serialize(ticket), Lifetime), options);
    }

    /// <summary>The waiting sign-in this answer belongs to, removed in the same step; null when there is none.</summary>
    public SignInTicket? Take(HttpContext context, string? state)
    {
        if (context.Request.Cookies[Cookie] is not { } value)
            return null;
        context.Response.Cookies.Delete(Cookie, Options);
        try
        {
            var ticket = JsonSerializer.Deserialize<SignInTicket>(protector.Unprotect(value));
            return ticket is not null && state is not null &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(ticket.State), Encoding.UTF8.GetBytes(state)) ? ticket : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException) { return null; }
    }
}
