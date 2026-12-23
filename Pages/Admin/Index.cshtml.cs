using Acre.Administration;
using Acre.Data;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Maintainer)]
public sealed class IndexModel(AcreDb db, TimeProvider time) : AdminPage
{
    public bool SmtpReady { get; private set; }
    public IntegrationSummary[] Sources { get; private set; } = [];
    public int Groups { get; private set; }
    public int Accounts { get; private set; }
    public int UnownedAccounts { get; private set; }
    public int Ignored { get; private set; }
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
        Sources = await IntegrationSummary.Query(db, time.GetUtcNow()).ToArrayAsync(ct);
        var available = AdminQueries.Groups(db).Where(g => !g.Group.Missing && !g.Group.Foreign && g.Source.Enabled);
        var organization = await Organization.LoadAsync(db, [], ct);
        var ignored = organization.Ignored();
        Groups = await available.CountAsync(ct);
        Ignored = ignored.Length == 0 ? 0 : await available.CountAsync(g => g.LinkedToId == null && g.Setting != null && g.Setting.FolderId != null &&
            ignored.Contains(g.Setting.FolderId.Value), ct);
        Unowned = await AdminQueries.Unowned(available, organization.WithInheritedOwner(), ignored).CountAsync(ct);
        var accounts = AdminQueries.ReviewedAccounts(db, ignored);
        Accounts = await accounts.CountAsync(ct);
        UnownedAccounts = Accounts == 0 ? 0 : await AdminQueries.Unowned(accounts, organization.WithInheritedOwner(), ignored).CountAsync(ct);
        Active = await db.Reviews.CountAsync(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked, ct);
        Blocked = await db.Reviews.CountAsync(r => r.State == ReviewState.Blocked, ct);
        Overdue = await db.Reviews.CountAsync(r => r.Overdue && (r.State == ReviewState.Open || r.State == ReviewState.Blocked), ct);
        Unresolved = await db.Reviews.CountAsync(r => r.State == ReviewState.IssueReported && r.ResolutionNote == null, ct);
        FailedMail = await db.Outbox.CountAsync(j => j.State == JobState.Failed, ct);
        Alerts = await db.Alerts.AsNoTracking().Where(a => a.ClearedAt == null)
            .OrderByDescending(a => a.OpenedAt).ThenByDescending(a => a.Id).Take(10).ToArrayAsync(ct);
    }
}
