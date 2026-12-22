using Acre.Administration;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Acre.Pages.Admin;

/// <summary>Certificate authorities trusted for LDAPS, SMTP and Microsoft Graph, in addition to the system trust store.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class TrustModel(TrustService trust) : AdminPage
{
    public IReadOnlyList<TrustedCertificate> Certificates { get; private set; } = [];

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public async Task<IActionResult> OnPostUploadAsync(IFormFile? file, CancellationToken ct)
    {
        try
        {
            if (file is null || file.Length == 0) throw new UserError("err.cert-missing");
            if (file.Length > CertificateAuthority.MaxFileBytes) throw new UserError("err.cert-size", CertificateAuthority.MaxFileBytes / 1024);
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var (added, known) = await trust.AddAsync(buffer.ToArray(), Actor, ct);
            Tell(added > 0 ? "notice.trust-added" : "notice.trust-known", added, known);
            return RedirectToPage();
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    public async Task<IActionResult> OnPostRemoveAsync(long id, CancellationToken ct)
    {
        Tell(await trust.RemoveAsync(id, Actor, ct) ? "notice.trust-removed" : "notice.no-changes");
        return RedirectToPage();
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        Certificates = await trust.ListAsync(ct);
        return Page();
    }
}
