using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Acre.Administration;
using Acre.Data;
using Acre.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>
/// The activity history: alerts, synchronization runs, membership changes, mail jobs and the audit log, each as a table that can be
/// searched, filtered by state and date, sorted by column and exported as CSV with the same filters.
/// </summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class OperationsModel(AcreDb db, Acre.Notifications.MailControl mail, Acre.Notifications.OutboxDelivery delivery) : AdminPage
{
    public const int ExportLimit = 100_000;
    public static readonly IReadOnlyList<string> TabKeys = ["alerts", "sync", "changes", "outbox", "audit"];

    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "alerts";
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? State { get; set; }
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public string? Code { get; set; }
    [BindProperty(SupportsGet = true)] public long? ReviewId { get; set; }
    [BindProperty(SupportsGet = true)] public long? SourceId { get; set; }
    /// <summary>Changes of groups now in this folder or below it; 0 for groups in no folder.</summary>
    [BindProperty(SupportsGet = true)] public long? FolderId { get; set; }
    [BindProperty(SupportsGet = true)] public long? GroupId { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? To { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public string? Dir { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;

    public AlertRow[] Alerts { get; private set; } = [];
    public SyncRow[] SyncRuns { get; private set; } = [];
    public DeliveryRow[] Outbox { get; private set; } = [];
    public AuditRow[] Audit { get; private set; } = [];
    public ChangeRow[] Changes { get; private set; } = [];
    public Organization? Folders { get; private set; }
    public string? GroupName { get; private set; }
    public int Total { get; private set; }
    public bool HasNext { get; private set; }
    public (long Id, string Name)[] Sources { get; private set; } = [];
    public string[] Actions { get; private set; } = [];
    public string[] Outcomes { get; private set; } = [];
    public Acre.Notifications.MailState? MailState { get; private set; }

    [Requires(ConsoleRole.Admin)]
    public Task<IActionResult> OnPostPauseAsync(CancellationToken ct) => MailActionAsync(async () => { await mail.PauseAsync(Actor, ct); Tell("notice.mail-paused"); });

    [Requires(ConsoleRole.Admin)]
    public Task<IActionResult> OnPostResumeAsync(CancellationToken ct) => MailActionAsync(async () => { await mail.ResumeAsync(Actor, ct); Tell("notice.mail-resumed"); });

    [Requires(ConsoleRole.Admin)]
    public Task<IActionResult> OnPostDiscardAsync(CancellationToken ct) =>
        MailActionAsync(async () => Tell("notice.mail-discarded", await mail.DiscardAsync(Actor, ct)));

    public Task<IActionResult> OnPostRetryAsync(long? id, CancellationToken ct) =>
        MailActionAsync(async () => Tell("notice.mail-retried", await delivery.RetryAsync(id, Actor, ct)));

    private async Task<IActionResult> MailActionAsync(Func<Task> action)
    {
        await action();
        return RedirectToPage(new { tab = "outbox" });
    }

    /// <summary>The state filter choices of the current tab, as value and resource key.</summary>
    public IReadOnlyList<(string Value, string Label)> States => Tab switch
    {
        "alerts" => [("open", "ops.state.open"), ("cleared", "ops.state.cleared")],
        "sync" => [("running", "ops.run.running"), ("complete", "ops.run.complete"), ("incomplete", "ops.run.incomplete")],
        "outbox" => Enum.GetNames<JobState>().Select(n => (n.ToLowerInvariant(), $"enum.JobState.{n}")).ToArray(),
        "changes" => Enum.GetNames<ChangeKind>().Select(n => (n.ToLowerInvariant(), $"enum.ChangeKind.{n}")).ToArray(),
        _ => Outcomes.Select(o => (o, $"audit.outcome.{o}")).ToArray()
    };

    /// <summary>The sortable columns of the current tab; the first is the default, newest first.</summary>
    public IReadOnlyList<string> SortKeys => Tab switch
    {
        "alerts" => ["opened", "cleared"],
        "sync" => ["started", "completed", "source"],
        "outbox" => ["id", "kind", "state", "attempts", "due", "accepted"],
        "changes" => ["at", "group", "member", "kind"],
        _ => ["at", "action", "actor", "target", "outcome"]
    };

    public string SortKey => Sort is { } sort && SortKeys.Contains(sort) ? sort : SortKeys[0];
    public bool Descending => Sort is null || !SortKeys.Contains(Sort) ? Dir != "asc" : Dir == "desc";
    public bool Filtered => Q is not null || State is not null || Kind is not null || Code is not null || ReviewId is not null ||
                            SourceId is not null || FolderId is not null || GroupId is not null || From is not null || To is not null;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!Normalize())
            return BadRequest();
        P = AdminInput.Page(P);
        await LoadChoicesAsync(ct);
        switch (Tab)
        {
            case "alerts": Alerts = await ReadPageAsync(AlertQuery(), ct); break;
            case "sync": SyncRuns = await ReadPageAsync(SyncQuery(), ct); break;
            case "changes": Changes = await ReadPageAsync(ChangeQuery(), ct); break;
            case "outbox":
                Outbox = await ReadPageAsync(OutboxQuery(), ct);
                MailState = await mail.ReadAsync(ct);
                break;
            default: Audit = await ReadPageAsync(AuditQuery(), ct); break;
        }
        return Page();
    }

    /// <summary>The rows matching the current filters and sort order, in the reader's language, as CSV.</summary>
    public async Task<IActionResult> OnGetExportAsync(CancellationToken ct)
    {
        if (!Normalize())
            return BadRequest();
        await LoadChoicesAsync(ct);
        var ui = Ui;
        string Time(DateTimeOffset? at) => Csv.Time(ui, at);
        string[] header;
        IEnumerable<string?[]> rows;
        switch (Tab)
        {
            case "alerts":
                header = ["ops.col.message", "ops.col.opened", "ops.col.cleared", "ops.col.state", "ops.col.link"];
                rows = (await AlertQuery().Take(ExportLimit).ToArrayAsync(ct)).Select(a => new[]
                {
                    ui.Msg(a.Message), Time(a.OpenedAt), Time(a.ClearedAt), ui.T(a.ClearedAt is null ? "ops.state.open" : "ops.state.cleared"), a.Link
                });
                break;
            case "sync":
                header = ["ops.col.source", "ops.col.started", "ops.col.completed", "ops.col.inventory", "ops.col.diagnostic"];
                rows = (await SyncQuery().Take(ExportLimit).ToArrayAsync(ct)).Select(r => new[]
                {
                    r.Source, Time(r.Started), Time(r.Completed), ui.T(r.StateKey), r.Error is null ? "" : ui.Msg(r.Error)
                });
                break;
            case "changes":
                var folders = Folders!;
                header = ["ops.col.time", "changes.col.kind", "changes.col.group", "changes.col.group-id", "ops.col.source", "changes.col.folder",
                    "changes.col.member", "changes.col.member-kind", "changes.col.member-mail", "changes.col.member-id"];
                rows = (await ChangeQuery().Take(ExportLimit).ToArrayAsync(ct)).Select(c => new[]
                {
                    Time(c.At), ui.Enum(c.Kind), c.GroupName, c.GroupExternalId, c.Source, folders.Path(c.FolderId, ui),
                    c.MemberName, c.MemberKind is { } kind ? ui.Enum(kind) : null, c.MemberAddress, c.MemberExternalId
                });
                break;
            case "outbox":
                header = ["outbox.col.job", "ops.col.review", "outbox.col.packet", "outbox.col.recipient", "outbox.col.kind", "outbox.col.state",
                    "outbox.col.attempts", "outbox.col.next", "outbox.col.accepted", "ops.col.diagnostic"];
                rows = (await OutboxQuery().Take(ExportLimit).ToArrayAsync(ct)).Select(j => new[]
                {
                    j.Id.ToString(CultureInfo.InvariantCulture), j.ReviewId?.ToString(CultureInfo.InvariantCulture),
                    j.PacketId?.ToString(CultureInfo.InvariantCulture), j.Recipient, ui.Enum(j.Kind), ui.Enum(j.State),
                    j.Attempts.ToString(CultureInfo.InvariantCulture), j.State == JobState.Pending ? Time(j.Due) : "", Time(j.Accepted),
                    j.Error is null ? "" : ui.Msg(j.Error)
                });
                break;
            default:
                header = ["ops.col.time", "ops.col.action", "ops.col.code", "ops.col.actor", "ops.col.target", "ops.col.outcome", "ops.col.client-ip"];
                rows = (await AuditQuery().Take(ExportLimit).ToArrayAsync(ct)).Select(a => new[]
                {
                    Time(a.At), ui.Code("audit.action", a.Action), a.Action, a.ActorName, a.Target, ui.Code("audit.outcome", a.Outcome), a.ClientIp
                });
                break;
        }

        return Csv.Download(ui, Tab, header, rows);
    }

    /// <summary>A link to this list with one filter changed. The page resets because the rows change.</summary>
    public string Link(string? handler = null, params (string Key, string? Value)[] changes)
    {
        var query = new Dictionary<string, string?>
        {
            ["tab"] = Tab, ["q"] = Q, ["state"] = State, ["kind"] = Kind, ["code"] = Code,
            ["reviewId"] = ReviewId?.ToString(CultureInfo.InvariantCulture), ["sourceId"] = SourceId?.ToString(CultureInfo.InvariantCulture), ["folderId"] = FolderId?.ToString(CultureInfo.InvariantCulture),
            ["groupId"] = GroupId?.ToString(CultureInfo.InvariantCulture),
            ["from"] = From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["to"] = To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["sort"] = Sort, ["dir"] = Dir, ["handler"] = handler, ["size"] = SizeRoute?.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var (key, value) in changes)
            query[key] = value;
        return QueryHelpers.AddQueryString(Url.Page("Operations")!, query.Where(x => !string.IsNullOrEmpty(x.Value)));
    }

    /// <summary>Sorts by the column, or reverses the order when it already is the sort column.</summary>
    public string SortLink(string key) =>
        Link(null, ("sort", key), ("dir", key == SortKey ? Descending ? "asc" : "desc" : key == SortKeys[0] ? "desc" : "asc"));

    public IReadOnlyDictionary<string, string?> PagerQuery => new Dictionary<string, string?>
    {
        ["tab"] = Tab, ["q"] = Q, ["state"] = State, ["kind"] = Kind, ["code"] = Code,
        ["reviewId"] = ReviewId?.ToString(CultureInfo.InvariantCulture), ["sourceId"] = SourceId?.ToString(CultureInfo.InvariantCulture), ["folderId"] = FolderId?.ToString(CultureInfo.InvariantCulture),
            ["groupId"] = GroupId?.ToString(CultureInfo.InvariantCulture),
        ["from"] = From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["to"] = To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["sort"] = Sort, ["dir"] = Dir
    };

    private bool Normalize()
    {
        if (!ModelState.IsValid || !TabKeys.Contains(Tab))
            return false;
        Q = AdminInput.Optional(Q);
        if (Q is { Length: > 200 })
            return false;
        State = AdminInput.Optional(State);
        if (State is { Length: > 64 } || (State is not null && Tab != "audit" && States.All(s => s.Value != State)))
            return false;
        Kind = AdminInput.Optional(Kind);
        if (Kind is not null && (Tab != "outbox" || !Enum.TryParse<JobKind>(Kind, out _)))
            return false;
        Code = AdminInput.Optional(Code);
        if (Code is { Length: > 100 } || (Code is not null && Tab != "audit"))
            return false;
        if ((ReviewId is not null && Tab != "outbox") || (SourceId is not null && Tab is not ("sync" or "changes")) ||
            ((FolderId is not null || GroupId is not null) && Tab != "changes") || FolderId < 0)
            return false;
        if (Dir is not (null or "asc" or "desc") || (Sort is not null && !SortKeys.Contains(Sort)))
            return false;
        if (From is { } from && To is { } to && from > to)
            (From, To) = (to, from);
        return true;
    }

    private async Task LoadChoicesAsync(CancellationToken ct)
    {
        if (Tab is "sync" or "changes")
            Sources = (await db.Sources.AsNoTracking().OrderBy(s => s.Name).Select(s => new { s.Id, s.Name }).ToArrayAsync(ct))
                .Select(s => (s.Id, s.Name)).ToArray();
        if (Tab == "changes")
        {
            Folders = await Organization.LoadAsync(db, [], ct);
            if (GroupId is { } group)
                GroupName = await db.Objects.AsNoTracking().Where(o => o.Id == group).Select(o => o.Name).SingleOrDefaultAsync(ct);
        }
        if (Tab == "audit")
        {
            Actions = await db.Audit.AsNoTracking().Select(a => a.Action).Distinct().OrderBy(a => a).ToArrayAsync(ct);
            Outcomes = await db.Audit.AsNoTracking().Select(a => a.Outcome).Distinct().OrderBy(a => a).ToArrayAsync(ct);
        }
    }

    private (DateTimeOffset? Start, DateTimeOffset? End) Range()
    {
        var zone = Ui.Formatting.Zone;
        DateTimeOffset At(DateOnly day)
        {
            var local = day.ToDateTime(TimeOnly.MinValue);
            return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        }
        return (From is { } from ? At(from) : null, To is { } to ? At(to.AddDays(1)) : null);
    }

    private IQueryable<AlertRow> AlertQuery()
    {
        var (start, end) = Range();
        var rows = db.AlertEvents.AsNoTracking().AsQueryable();
        if (Q is { } q)
            rows = rows.Where(a => EF.Functions.ILike(a.Message, AdminInput.SearchPattern(q)) || EF.Functions.ILike(a.AlertKey, AdminInput.SearchPattern(q)));
        if (State == "open") rows = rows.Where(a => a.ClearedAt == null);
        if (State == "cleared") rows = rows.Where(a => a.ClearedAt != null);
        if (start is { } s) rows = rows.Where(a => a.OpenedAt >= s);
        if (end is { } e) rows = rows.Where(a => a.OpenedAt < e);
        var projected = rows.Select(a => new AlertRow { Id = a.Id, Message = a.Message, Link = a.Link, OpenedAt = a.OpenedAt, ClearedAt = a.ClearedAt });
        return SortKey switch
        {
            "cleared" => Order(projected, a => a.ClearedAt, a => a.Id),
            _ => Order(projected, a => a.OpenedAt, a => a.Id)
        };
    }

    private IQueryable<SyncRow> SyncQuery()
    {
        var (start, end) = Range();
        var rows = from run in db.SyncRuns.AsNoTracking()
            join source in db.Sources.AsNoTracking() on run.SourceId equals source.Id
            select new SyncRow
            {
                Id = run.Id, SourceId = source.Id, Source = source.Name, Started = run.StartedAt, Completed = run.CompletedAt,
                InventoryComplete = run.InventoryComplete, Error = run.Error
            };
        if (SourceId is { } id) rows = rows.Where(r => r.SourceId == id);
        if (Q is { } q)
            rows = rows.Where(r => EF.Functions.ILike(r.Source, AdminInput.SearchPattern(q)) || EF.Functions.ILike(r.Error!, AdminInput.SearchPattern(q)));
        rows = State switch
        {
            "running" => rows.Where(r => r.Completed == null),
            "complete" => rows.Where(r => r.Completed != null && r.InventoryComplete),
            "incomplete" => rows.Where(r => r.Completed != null && !r.InventoryComplete),
            _ => rows
        };
        if (start is { } s) rows = rows.Where(r => r.Started >= s);
        if (end is { } e) rows = rows.Where(r => r.Started < e);
        return SortKey switch
        {
            "completed" => Order(rows, r => r.Completed, r => r.Id),
            "source" => Order(rows, r => r.Source, r => r.Id),
            _ => Order(rows, r => r.Started, r => r.Id)
        };
    }

    private IQueryable<ChangeRow> ChangeQuery()
    {
        var (start, end) = Range();
        var rows = ChangeHistory.Query(db);
        if (GroupId is { } group) rows = rows.Where(r => r.GroupId == group);
        if (SourceId is { } source) rows = rows.Where(r => r.SourceId == source);
        if (FolderId == 0)
            rows = rows.Where(r => r.FolderId == null);
        else if (FolderId is { } folder && Folders is { } tree)
            rows = ChangeHistory.InFolders(rows, tree.Folders.Where(f => tree.IsDescendantOrSelf(f.Id, folder)).Select(f => f.Id).ToArray());
        if (State is not null && Enum.TryParse<ChangeKind>(State, ignoreCase: true, out var kind)) rows = rows.Where(r => r.Kind == kind);
        if (Q is { } q)
        {
            var pattern = AdminInput.SearchPattern(q);
            rows = rows.Where(r => EF.Functions.ILike(r.GroupName, pattern) || EF.Functions.ILike(r.GroupExternalId, pattern)
                || EF.Functions.ILike(r.MemberName!, pattern) || EF.Functions.ILike(r.MemberAddress!, pattern));
        }
        if (start is { } s) rows = rows.Where(r => r.At >= s);
        if (end is { } e) rows = rows.Where(r => r.At < e);
        return SortKey switch
        {
            "group" => Order(rows, r => r.GroupName, r => r.Id),
            "member" => Order(rows, r => r.MemberName, r => r.Id),
            "kind" => Order(rows, r => r.Kind, r => r.Id),
            _ => Order(rows, r => r.At, r => r.Id)
        };
    }

    private IQueryable<DeliveryRow> OutboxQuery()
    {
        var (start, end) = Range();
        var jobs = db.Outbox.AsNoTracking().AsQueryable();
        if (ReviewId is { } id) jobs = jobs.Where(j => j.ReviewId == id);
        if (State is not null && Enum.TryParse<JobState>(State, ignoreCase: true, out var state)) jobs = jobs.Where(j => j.State == state);
        if (Kind is not null && Enum.TryParse<JobKind>(Kind, out var kind)) jobs = jobs.Where(j => j.Kind == kind);
        if (Q is { } q) jobs = jobs.Where(j => EF.Functions.ILike(j.LastError!, AdminInput.SearchPattern(q)) || EF.Functions.ILike(j.Recipient!, AdminInput.SearchPattern(q)));
        if (start is { } s) jobs = jobs.Where(j => j.CreatedAt >= s);
        if (end is { } e) jobs = jobs.Where(j => j.CreatedAt < e);
        var rows = jobs.Select(j => new DeliveryRow
        {
            Id = j.Id, ReviewId = j.ReviewId, PacketId = j.PacketId, Recipient = j.Recipient, Kind = j.Kind, State = j.State, Attempts = j.Attempts, Due = j.DueAt, Accepted = j.AcceptedAt, Error = j.LastError
        });
        return SortKey switch
        {
            "kind" => Order(rows, j => j.Kind, j => j.Id),
            "state" => Order(rows, j => j.State, j => j.Id),
            "attempts" => Order(rows, j => j.Attempts, j => j.Id),
            "due" => Order(rows, j => j.Due, j => j.Id),
            "accepted" => Order(rows, j => j.Accepted, j => j.Id),
            _ => Order(rows, j => j.Id, j => j.Id)
        };
    }

    private IQueryable<AuditRow> AuditQuery()
    {
        var (start, end) = Range();
        var rows = from entry in db.Audit.AsNoTracking()
            join user in db.Users.AsNoTracking() on entry.Actor equals user.Id into users
            from user in users.DefaultIfEmpty()
            select new AuditRow
            {
                Id = entry.Id, At = entry.At, Action = entry.Action, Actor = entry.Actor, ActorName = user.Email ?? db.SsoAccounts.Where(a => a.UserId == entry.Actor).Select(a => a.Label).FirstOrDefault() ?? entry.Actor,
                Target = entry.Target, Outcome = entry.Outcome, ClientIp = entry.ClientIp
            };
        if (Q is { } q)
        {
            var pattern = AdminInput.SearchPattern(q);
            rows = rows.Where(a => EF.Functions.ILike(a.ActorName, pattern) || EF.Functions.ILike(a.Action, pattern) || EF.Functions.ILike(a.Target, pattern)
                || EF.Functions.ILike(a.ClientIp!, pattern));
        }
        if (Code is { } action) rows = rows.Where(a => a.Action == action);
        if (State is { } outcome) rows = rows.Where(a => a.Outcome == outcome);
        if (start is { } s) rows = rows.Where(a => a.At >= s);
        if (end is { } e) rows = rows.Where(a => a.At < e);
        return SortKey switch
        {
            "action" => Order(rows, a => a.Action, a => a.Id),
            "actor" => Order(rows, a => a.ActorName, a => a.Id),
            "target" => Order(rows, a => a.Target, a => a.Id),
            "outcome" => Order(rows, a => a.Outcome, a => a.Id),
            _ => Order(rows, a => a.At, a => a.Id)
        };
    }

    private IQueryable<T> Order<T, TKey>(IQueryable<T> rows, Expression<Func<T, TKey>> key, Expression<Func<T, long>> id) =>
        Descending ? rows.OrderByDescending(key).ThenByDescending(id) : rows.OrderBy(key).ThenBy(id);

    private async Task<T[]> ReadPageAsync<T>(IQueryable<T> query, CancellationToken ct)
    {
        Total = await query.CountAsync(ct);
        var rows = await query.Skip((P - 1) * Size).Take(Size + 1).ToArrayAsync(ct);
        HasNext = rows.Length > Size;
        return HasNext ? rows[..Size] : rows;
    }

    public sealed class AlertRow
    {
        public long Id { get; init; }
        public string Message { get; init; } = "";
        public string? Link { get; init; }
        public DateTimeOffset OpenedAt { get; init; }
        public DateTimeOffset? ClearedAt { get; init; }
    }

    public sealed class SyncRow
    {
        public long Id { get; init; }
        public long SourceId { get; init; }
        public string Source { get; init; } = "";
        public DateTimeOffset Started { get; init; }
        public DateTimeOffset? Completed { get; init; }
        public bool InventoryComplete { get; init; }
        public string? Error { get; init; }
        public string StateKey => Completed is null ? "ops.run.running" : InventoryComplete ? "ops.run.complete" : "ops.run.incomplete";
        public string Tone => Completed is null ? "blue" : InventoryComplete ? "green" : "yellow";
    }

    public sealed class DeliveryRow
    {
        public long Id { get; init; }
        public long? ReviewId { get; init; }
        public long? PacketId { get; init; }
        public string? Recipient { get; init; }
        public JobKind Kind { get; init; }
        public JobState State { get; init; }
        public int Attempts { get; init; }
        public DateTimeOffset Due { get; init; }
        public DateTimeOffset? Accepted { get; init; }
        public string? Error { get; init; }
    }

    public sealed class AuditRow
    {
        public long Id { get; init; }
        public DateTimeOffset At { get; init; }
        public string Action { get; init; } = "";
        public string Actor { get; init; } = "";
        public string ActorName { get; init; } = "";
        public string Target { get; init; } = "";
        public string Outcome { get; init; } = "";
        public string? ClientIp { get; init; }
    }
}

/// <summary>CSV for spreadsheets. Cells that a spreadsheet would run as a formula are prefixed so they stay text.</summary>
public static class Csv
{
    /// <summary>A file named after its content and today's date. The titles are text keys; the separator follows the language.</summary>
    public static FileContentResult Download(Ui ui, string content, IEnumerable<string> header, IEnumerable<string?[]> rows)
    {
        var csv = Write(header.Select(k => ui.T(k)), rows, ui.Formatting.Culture.TextInfo.ListSeparator);
        return new FileContentResult(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv; charset=utf-8")
        {
            FileDownloadName = $"acre-{content}-{TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ui.Formatting.Zone):yyyy-MM-dd}.csv"
        };
    }

    public static string Time(Ui ui, DateTimeOffset? at) => at is { } value
        ? TimeZoneInfo.ConvertTime(value, ui.Formatting.Zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) : "";

    public static string Write(IEnumerable<string> header, IEnumerable<string?[]> rows, string separator)
    {
        var sb = new StringBuilder();
        Line(sb, header.ToArray(), separator);
        foreach (var row in rows)
            Line(sb, row, separator);
        return sb.ToString();
    }

    public static string Cell(string? value, string separator)
    {
        value ??= "";
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return value.Contains(separator, StringComparison.Ordinal) || value.IndexOfAny(['"', '\n', '\r']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }

    private static void Line(StringBuilder sb, string?[] cells, string separator)
    {
        sb.Append(string.Join(separator, cells.Select(c => Cell(c, separator))));
        sb.Append("\r\n");
    }
}
