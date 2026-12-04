using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class IntegrationsModel(AcreDb db, DirectoryService directory) : AdminPage
{
    public IntegrationSummary[] Sources { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
        .Select(s => new IntegrationSummary(s.Id, s.Name, s.Kind, s.Enabled, s.ConnectionTestedAt, s.LastAttemptAt, s.LastSuccessAt,
            s.SyncRequestedAt, s.LastError)).ToArrayAsync(ct);

    public async Task<IActionResult> OnPostTestAsync(long id, CancellationToken ct)
    {
        await TestSourceAsync(directory, db, id, ct);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSyncAsync(long id, CancellationToken ct)
    {
        try
        {
            await directory.RequestSyncAsync(id, Actor, ct);
            Tell("notice.sync-queued");
        }
        catch (UserError error)
        {
            Warn(error.Text);
        }
        return RedirectToPage();
    }
}

public sealed record IntegrationSummary(long Id, string Name, DirectoryKind Kind, bool Enabled, DateTimeOffset? Tested,
    DateTimeOffset? LastAttempt, DateTimeOffset? LastSuccess, DateTimeOffset? Queued, string? Error)
{
    /// <summary>Resource key of the source's state. A successful run can still report incomplete group coverage.</summary>
    public string Status => !Enabled ? "source.status.disabled" : Tested is null ? "source.status.untested"
        : LastSuccess is { } success && success >= LastAttempt ? Error is null ? "source.status.connected" : "source.status.coverage"
        : Error is not null ? "source.status.failed" : "source.status.awaiting";
}
