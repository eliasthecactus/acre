using Acre.Administration;
using System.ComponentModel.DataAnnotations;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Admin)]
public sealed class SourceModel(AcreDb db, DirectoryService directory) : AdminPage
{
    public DirectorySource? Source { get; private set; }
    public SourceForm Input { get; private set; } = null!;
    public string? TestError { get; private set; }

    public Task<IActionResult> OnGetAsync(long? id, CancellationToken ct) => ShowAsync(id, ct);

    public async Task<IActionResult> OnPostSaveAsync(long? id, SourceForm input, bool test, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(id, ct);
        try
        {
            id = await directory.SaveSourceAsync(id, new SourceInput(input.Kind, input.Name, input.Enabled, input.SyncMinutes, input.Host,
                input.Port, input.StartTls, input.UseGlobalCatalog, input.SearchBase, input.BindName, input.TenantId, input.ClientId,
                input.CertificatePath, input.Secret, input.ClearSecret, input.BaseUrl,
                input.ReadSignIns), Actor, ct);
            Tell("notice.source-saved");
            if (test)
                await TestSourceAsync(directory, db, id.Value, ct);
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    public async Task<IActionResult> OnPostTestAsync(long id, CancellationToken ct)
    {
        await TestSourceAsync(directory, db, id, ct);
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostSyncAsync(long id, CancellationToken ct)
    {
        try
        {
            await directory.RequestSyncAsync(id, Actor, ct);
            Tell("notice.sync-queued");
            return RedirectToPage(new { id });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(id, ct);
        }
    }

    private async Task<IActionResult> ShowAsync(long? id, CancellationToken ct)
    {
        Source = id is { } key ? await db.Sources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == key, ct) : null;
        if (id is not null && Source is null)
            return NotFound();
        if (Source is { } source)
        {
            Input = new SourceForm
            {
                Kind = source.Kind, Name = source.Name, Enabled = source.Enabled, Host = source.Host, Port = source.Port,
                StartTls = source.StartTls, UseGlobalCatalog = source.UseGlobalCatalog, SearchBase = source.SearchBase,
                BindName = source.BindName, TenantId = source.TenantId, ClientId = source.ClientId,
                CertificatePath = source.CertificatePath, SyncMinutes = source.SyncMinutes, BaseUrl = source.BaseUrl,
                ReadSignIns = source.ReadSignIns
            };
            TestError = await db.Alerts.AsNoTracking().Where(a => a.Key == $"directory:test:{source.Id}" && a.ClearedAt == null)
                .Select(a => a.Message).SingleOrDefaultAsync(ct);
        }
        else Input = new SourceForm();
        return Page();
    }

    public sealed class SourceForm
    {
        public DirectoryKind Kind { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(200, ErrorMessage = "val.length"), Display(Name = "field.name")] public string? Name { get; set; }
        public bool Enabled { get; set; } = true;
        [StringLength(255, ErrorMessage = "val.length"), Display(Name = "field.host")] public string? Host { get; set; }
        [Range(1, 65535, ErrorMessage = "val.range"), Display(Name = "field.port")] public int Port { get; set; } = 636;
        public bool StartTls { get; set; }
        public bool UseGlobalCatalog { get; set; } = true;
        [StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.search-base")] public string? SearchBase { get; set; }
        [StringLength(1024, ErrorMessage = "val.length"), Display(Name = "field.bind-name")] public string? BindName { get; set; }
        [StringLength(100, ErrorMessage = "val.length"), Display(Name = "field.tenant-id")] public string? TenantId { get; set; }
        [StringLength(100, ErrorMessage = "val.length"), Display(Name = "field.client-id")] public string? ClientId { get; set; }
        [StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.certificate-path")] public string? CertificatePath { get; set; }
        [StringLength(8192, ErrorMessage = "val.length"), Display(Name = "field.secret")] public string? Secret { get; set; }
        public bool ClearSecret { get; set; }
        public bool ReadSignIns { get; set; }
        [StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.base-url")] public string? BaseUrl { get; set; }
        [Range(1, 43200, ErrorMessage = "val.range"), Display(Name = "field.sync-minutes")] public int SyncMinutes { get; set; } = 60;
    }
}
