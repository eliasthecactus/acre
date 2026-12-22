using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Maintainer)]
public sealed class IntegrationsModel(AcreDb db, DirectoryService directory, TimeProvider time) : AdminPage
{
    public IntegrationSummary[] Sources { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Sources = await IntegrationSummary.Query(db, time.GetUtcNow()).ToArrayAsync(ct);

    [Requires(ConsoleRole.Admin)]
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
    DateTimeOffset? LastAttempt, DateTimeOffset? LastSuccess, DateTimeOffset? Queued, string? Error, bool Running)
{
    /// <summary>Every source with its state, including whether a sync is running right now.</summary>
    public static IQueryable<IntegrationSummary> Query(AcreDb db, DateTimeOffset now)
    {
        var interrupted = now - DirectoryService.RunLimit;
        return db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new IntegrationSummary(s.Id, s.Name, s.Kind, s.Enabled, s.ConnectionTestedAt, s.LastAttemptAt, s.LastSuccessAt,
                s.SyncRequestedAt, s.LastError, db.SyncRuns.Any(r => r.SourceId == s.Id && r.CompletedAt == null && r.StartedAt > interrupted)));
    }

    /// <summary>
    /// Resource key of the source's state. A running or queued sync is shown as such: the previous result is only shown
    /// when nothing is pending. A successful run can still report incomplete group coverage.
    /// </summary>
    public string Status => !Enabled ? "source.status.disabled" : Tested is null ? "source.status.untested"
        : Running ? "source.status.running" : Queued is not null ? "source.status.queued"
        : LastSuccess is { } success && success >= LastAttempt ? Error is null ? "source.status.connected" : "source.status.coverage"
        : Error is not null ? "source.status.failed" : "source.status.awaiting";
}
