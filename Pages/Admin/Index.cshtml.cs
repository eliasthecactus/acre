using Acre.Data;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public sealed class IndexModel(AcreDb db) : AdminPage
{
    public bool SmtpReady { get; private set; }
    public IntegrationSummary[] Sources { get; private set; } = [];
    public int Groups { get; private set; }
    public int Unowned { get; private set; }
    public int Active { get; private set; }
    public int Blocked { get; private set; }
    public int Overdue { get; private set; }
    public int Unresolved { get; private set; }
    public int FailedMail { get; private set; }
    public Alert[] Alerts { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        SmtpReady = await db.Settings.AsNoTracking().AnyAsync(s => s.SmtpTestedAt != null, ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new IntegrationSummary(s.Id, s.Name, s.Kind, s.Enabled, s.ConnectionTestedAt, s.LastAttemptAt, s.LastSuccessAt,
                s.SyncRequestedAt, s.LastError)).ToArrayAsync(ct);
        var available = AdminQueries.Groups(db).Where(g => !g.Group.Missing && !g.Group.Foreign && g.Source.Enabled);
        var organization = await Organization.LoadAsync(db, [], ct);
        Groups = await available.CountAsync(ct);
        Unowned = await AdminQueries.Unowned(available, organization.WithInheritedOwner()).CountAsync(ct);
        Active = await db.Reviews.CountAsync(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked, ct);
        Blocked = await db.Reviews.CountAsync(r => r.State == ReviewState.Blocked, ct);
        Overdue = await db.Reviews.CountAsync(r => r.Overdue && (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        Unresolved = await db.Reviews.CountAsync(r => r.State == ReviewState.IssueReported && r.ResolutionNote == null, ct);
        FailedMail = await db.Outbox.CountAsync(j => j.State == JobState.Failed, ct);
        Alerts = await db.Alerts.AsNoTracking().Where(a => a.ClearedAt == null)
            .OrderByDescending(a => a.OpenedAt).ThenByDescending(a => a.Id).Take(10).ToArrayAsync(ct);
    }
}
