using Acre.Administration;
using Acre.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>The daily membership exports: list, download and an export on demand.</summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class ExportsModel(AcreDb db, MembershipExports exports) : AdminPage
{
    public Row[] Rows { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        Rows = await db.Exports.AsNoTracking().OrderByDescending(e => e.CreatedAt)
            .Select(e => new Row(e.Id, e.Day, e.CreatedAt, e.Manual, e.Groups, e.Rows, e.Content.Length)).ToArrayAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken ct)
    {
        var export = await exports.CreateAsync(true, Actor, ct);
        Tell("notice.export-created", export.Groups);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnGetDownloadAsync(long id, CancellationToken ct)
    {
        var export = await db.Exports.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        if (export is null)
            return NotFound();
        var bytes = await MembershipExports.ReadAsync(export, ct);
        await using (var tx = await db.WriteAsync(ct))
        {
            exports.RecordDownload(export, Actor);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return File(bytes, "text/csv; charset=utf-8", $"acre-memberships-{export.Day:yyyy-MM-dd}-{export.Id}.csv");
    }

    public sealed record Row(long Id, DateOnly Day, DateTimeOffset CreatedAt, bool Manual, int Groups, int Rows, int Bytes);
}
