using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using System.Text;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>The HTTPS certificate: Acre's own authority, uploads and signing requests.</summary>
[Requires(ConsoleRole.Admin)]
public sealed class CertificateModel(CertificateService certificates, TlsCertificateStore store, AcreDb db) : AdminPage
{
    public ActiveCertificate? Active { get; private set; }
    public PendingRequest? Pending { get; private set; }
    public (DateTimeOffset CreatedAt, DateTimeOffset NotAfter, string Host)? Root { get; private set; }
    public bool FromFiles => store.FromFiles;
    public string? Host { get; private set; }
    public string? Problem { get; private set; }
    public RequestForm RequestInput { get; private set; } = new();

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => ShowAsync(ct);

    public async Task<IActionResult> OnGetRootFileAsync(CancellationToken ct) =>
        await certificates.RootPemAsync(ct) is { } pem ? Download(pem, "application/pkix-cert", "acre-root-ca.crt") : NotFound();

    public IActionResult OnGetChainFile() =>
        certificates.ServedChainPem() is { } pem ? Download(pem, "application/x-pem-file", "acre-https.pem") : NotFound();

    public async Task<IActionResult> OnGetRequestFileAsync(CancellationToken ct) =>
        await certificates.RequestPemAsync(ct) is { } pem ? Download(pem, "application/pkcs10", "acre.csr") : NotFound();

    public Task<IActionResult> OnPostUploadAsync(IFormFile? file, IFormFile? key, string? password, CancellationToken ct) =>
        RunAsync(async () =>
        {
            var complete = await certificates.UploadAsync(await ReadAsync(file, ct) ?? [], await ReadAsync(key, ct), password, Actor, ct);
            Tell(complete ? "notice.cert-uploaded" : "notice.cert-uploaded-partial");
        }, ct);

    public Task<IActionResult> OnPostRequestAsync(RequestForm request, CancellationToken ct) =>
        RunAsync(async () =>
        {
            await certificates.CreateRequestAsync(request.Hosts, request.KeyType, request.Organization, request.Country, Actor, ct);
            Tell("notice.cert-request-created");
        }, ct, request);

    public Task<IActionResult> OnPostCompleteAsync(IFormFile? file, CancellationToken ct) =>
        RunAsync(async () =>
        {
            var complete = await certificates.CompleteRequestAsync(await ReadAsync(file, ct) ?? [], Actor, ct);
            Tell(complete ? "notice.cert-signed" : "notice.cert-signed-partial");
        }, ct);

    public Task<IActionResult> OnPostDiscardAsync(CancellationToken ct) =>
        RunAsync(async () => Tell(await certificates.DiscardRequestAsync(Actor, ct) ? "notice.cert-request-discarded" : "notice.no-changes"), ct);

    public Task<IActionResult> OnPostManagedAsync(CancellationToken ct) =>
        RunAsync(async () =>
        {
            await certificates.UseManagedAsync(Actor, ct);
            Tell("notice.cert-managed");
        }, ct);

    private async Task<IActionResult> RunAsync(Func<Task> act, CancellationToken ct, RequestForm? request = null)
    {
        try
        {
            await act();
            return RedirectToPage();
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct, request);
        }
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct, RequestForm? request = null)
    {
        Active = store.Active;
        Pending = await certificates.PendingAsync(ct);
        Root = await certificates.RootAsync(ct);
        Host = CertificateAuthority.HostOf(await db.Settings.AsNoTracking().Select(s => s.BaseUrl).SingleAsync(ct));
        Problem = await db.Alerts.AsNoTracking().Where(a => a.Key == CertificateService.AlertKey && a.ClearedAt == null)
            .Select(a => a.Message).SingleOrDefaultAsync(ct);
        RequestInput = request ?? new RequestForm { Hosts = Host };
        return Page();
    }

    private FileContentResult Download(string pem, string type, string name) => File(Encoding.ASCII.GetBytes(pem), type, name);

    private static async Task<byte[]?> ReadAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return null;
        if (file.Length > CertificateAuthority.MaxFileBytes) throw new UserError("err.cert-size", CertificateAuthority.MaxFileBytes / 1024);
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    public sealed class RequestForm
    {
        [StringLength(4000, ErrorMessage = "val.length"), Display(Name = "field.cert-hosts")] public string? Hosts { get; set; }
        public RequestKeyType KeyType { get; set; } = RequestKeyType.Rsa3072;
        [StringLength(64, ErrorMessage = "val.length"), Display(Name = "field.cert-organization")] public string? Organization { get; set; }
        [StringLength(2, ErrorMessage = "val.length"), Display(Name = "field.cert-country")] public string? Country { get; set; }
    }
}
