using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages.Account;

/// <summary>
/// Adds an authenticator to the signed-in account, right after the password was entered or the provider confirmed the person.
/// Open to sessions that may not enter the console yet: that is the case when the provider's setting requires the authenticator.
/// </summary>
[Authorize]
public sealed class EnrollModel(AcreDb db, UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn,
    AuditLog audit, EnrollmentTicket tickets, Ui ui) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    /// <summary>From <see cref="EnrollmentTicket"/>; without a valid one the account page asks for the password first.</summary>
    [BindProperty(SupportsGet = true)] public string? Ticket { get; set; }
    [BindProperty, Required(ErrorMessage = "val.required"), StringLength(16, ErrorMessage = "val.length"), Display(Name = "field.code")] public string Code { get; set; } = "";
    /// <summary>Whether the console stays closed without an authenticator.</summary>
    public bool Required => !User.MayEnter();
    public string? Key { get; private set; }
    /// <summary>The key in groups of four, easier to type by hand.</summary>
    public string? FormattedKey => Key is null ? null : string.Join(' ', Key.Chunk(4).Select(c => new string(c)));
    /// <summary>The otpauth URI as an inline SVG QR code. Rendered on the server, so the key never leaves the page.</summary>
    public string? QrSvg { get; private set; }
    public IReadOnlyList<string>? RecoveryCodes { get; private set; }
    public string ContinueUrl => Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : Url.Page("/Admin/Index")!;

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => EnrollAsync(false, ct);
    public Task<IActionResult> OnPostAsync(CancellationToken ct) => EnrollAsync(true, ct);

    private async Task<IActionResult> EnrollAsync(bool submit, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var user = await users.GetUserAsync(User);
        if (user is null) return Challenge();
        if (User.Role() is null) return Forbid();
        if (await users.GetTwoFactorEnabledAsync(user))
            return LocalRedirect(ContinueUrl);
        if (!tickets.Accepts(Ticket, user.Id))
            return RedirectToPage("/Admin/Account");
        if (await users.GetAuthenticatorKeyAsync(user) is not { } key)
        {
            Ensure(await users.ResetAuthenticatorKeyAsync(user));
            key = await users.GetAuthenticatorKeyAsync(user) ?? throw new InvalidOperationException("Authenticator key was not stored.");
            await signIn.RefreshSignInAsync(user);
        }
        Key = key;
        var issuer = ui.Brand.Name;
        var account = User.Identity?.Name ?? user.Email ?? user.Id;
        var uri = $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&digits=6&period=30";
        using (var qr = QRCoder.QRCodeGenerator.GenerateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.M))
            QrSvg = new QRCoder.SvgQRCode(qr).GetGraphic(4, "#000000", "#ffffff", true, QRCoder.SvgQRCode.SizingMode.ViewBoxAttribute);
        if (submit && ModelState.IsValid)
        {
            if (await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, Normalize(Code)))
            {
                Ensure(await users.SetTwoFactorEnabledAsync(user, true));
                RecoveryCodes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10)
                    ?? throw new InvalidOperationException("Recovery codes were not stored.")).ToArray();
                var clientIp = NetworkList.Text(HttpContext.Connection.RemoteIpAddress);
                audit.Record(user.Id, "admin.mfa.enroll", account, clientIp: clientIp);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                await signIn.SignInWithClaimsAsync(user, false, [new Claim("amr", "mfa")]);
                Key = null;
                QrSvg = null;
                return Page();
            }
            ModelState.AddModelError(string.Empty, ui.T("account.code-rejected"));
        }
        await tx.CommitAsync(ct);
        return Page();
    }

    internal static string Normalize(string value) => value.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded) throw new InvalidOperationException("Could not update the authentication of the account.");
    }
}
