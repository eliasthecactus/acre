using System.Buffers.Binary;
using System.Security.Claims;
using System.Security.Cryptography;
using Acre.Data;
using Acre.Localization;
using Acre.Reviews;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace Acre.Pages.Review;

[AllowAnonymous]
public sealed class IndexModel(ReviewService reviews, IDataProtectionProvider protection,
    IAuthorizationService authorization, Ui ui, TimeProvider time) : PageModel
{
    private const string CookieName = "__Secure-acre-review";
    private const string CleanPath = "/Review";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);
    private readonly IDataProtector session = protection.CreateProtector("Acre.ReviewSession.v1");

    [BindProperty] public ReviewDecision? Choice { get; set; }
    [BindProperty] public string? Comment { get; set; }
    [BindProperty] public long InvitationId { get; set; }
    [BindProperty] public int Version { get; set; }
    public SnapshotData? Snapshot { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public DateTimeOffset? Deadline { get; private set; }
    public bool IsFallback { get; private set; }
    public bool NeedsAdmin { get; private set; }
    public string? Message { get; private set; }
    public bool Recorded { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Request.Query.TryGetValue("token", out var raw))
        {
            ClearSession();
            if (raw.Count == 1 && raw[0] is { } token && await reviews.ExchangeAsync(token, ct) is { } credential)
                SetSession(credential);
            return LocalRedirect(CleanPath);
        }
        return await ShowAsync(ReadSession(), false, ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (Request.Query.ContainsKey("token"))
            return LocalRedirect(CleanPath);
        var credential = ReadSession();
        if (credential is null || credential.Value.InvitationId != InvitationId || credential.Value.Version != Version)
        {
            ModelState.Clear();
            Message = ui.T("review.msg.stale-form");
            return Page();
        }
        if (Choice is not (ReviewDecision.Approve or ReviewDecision.Issue))
            ModelState.AddModelError(nameof(Choice), ui.T("review.err.choice"));
        if (Choice == ReviewDecision.Issue && string.IsNullOrWhiteSpace(Comment))
            ModelState.AddModelError(nameof(Comment), ui.T("review.err.comment"));
        if (Comment is { Length: > 8000 })
            ModelState.AddModelError(nameof(Comment), ui.T("review.err.comment-length", 8000));
        return await ShowAsync(credential, ModelState.IsValid, ct);
    }

    private async Task<IActionResult> ShowAsync(ReviewCredential? credential, bool submit, CancellationToken ct)
    {
        if (credential is null)
        {
            Message = ui.T("review.msg.unavailable");
            return Page();
        }
        var adminId = (await authorization.AuthorizeAsync(User, "Admin")).Succeeded &&
            User.FindFirstValue(ClaimTypes.NameIdentifier) is { } id ? $"admin:{id}" : null;
        var access = await reviews.AccessAsync(credential.Value, adminId, submit, Choice, Comment, ct);
        switch (access.Status)
        {
            case ReviewAccessStatus.NeedsAdmin:
                NeedsAdmin = true;
                Message = ui.T("review.msg.needs-admin");
                break;
            case ReviewAccessStatus.Waiting:
                Message = ui.T("review.msg.waiting");
                break;
            case ReviewAccessStatus.Ready:
                Snapshot = access.Snapshot;
                CapturedAt = access.CapturedAt;
                Deadline = access.Deadline;
                IsFallback = access.IsFallback;
                InvitationId = credential.Value.InvitationId;
                Version = access.Version;
                break;
            case ReviewAccessStatus.Recorded:
                ClearSession();
                ModelState.Clear();
                Message = ui.T("review.msg.recorded");
                Recorded = true;
                break;
            default:
                ClearSession();
                ModelState.Clear();
                Message = ui.T("review.msg.not-current");
                break;
        }
        return Page();
    }

    private ReviewCredential? ReadSession()
    {
        if (!Request.Cookies.TryGetValue(CookieName, out var value) || value.Length > 512)
            return null;
        try
        {
            var payload = session.Unprotect(WebEncoders.Base64UrlDecode(value));
            if (payload.Length != 20 || BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(12)) <= time.GetUtcNow().UtcTicks)
                return null;
            var invitationId = BinaryPrimitives.ReadInt64LittleEndian(payload);
            var version = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(8));
            return invitationId > 0 && version > 0 ? new ReviewCredential(invitationId, version) : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private void SetSession(ReviewCredential credential)
    {
        var payload = new byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(payload, credential.InvitationId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), credential.Version);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(12), time.GetUtcNow().Add(SessionLifetime).UtcTicks);
        var options = Cookie();
        options.MaxAge = SessionLifetime;
        Response.Cookies.Append(CookieName, WebEncoders.Base64UrlEncode(session.Protect(payload)), options);
    }

    private void ClearSession() => Response.Cookies.Delete(CookieName, Cookie());

    private static CookieOptions Cookie() => new()
    {
        Path = CleanPath, Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, IsEssential = true
    };
}
