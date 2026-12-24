using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Acre.Infrastructure;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Acre.Organization;
using Acre.Reviews;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

public abstract class AdminPage : PageModel
{
    private int size = Acre.Web.Pager.DefaultSize;

    /// <summary>Rows per page on list pages, one of <see cref="Acre.Web.Pager.Sizes"/>; kept in the query string.</summary>
    [BindProperty(SupportsGet = true)]
    public int Size { get => size; set => size = Acre.Web.Pager.Normalize(value); }

    /// <summary>The page size for a URL, or null for the default so links stay short.</summary>
    public int? SizeRoute => Size == Acre.Web.Pager.DefaultSize ? null : Size;

    protected string Actor => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Admin identity is missing.");

    /// <summary>A confirmation shown after a redirect, stored as an encoded message so it renders in the reader's language.</summary>
    [TempData]
    public string? Notice { get; set; }

    /// <summary>Whether the notice reports success or a problem, such as a failed connection test.</summary>
    [TempData]
    public bool NoticeFailed { get; set; }

    protected Ui Ui => HttpContext.RequestServices.GetRequiredService<Ui>();
    protected void Tell(string key, params object?[] args) => Notice = new Msg(key, args).Encode();
    protected void Warn(string key, params object?[] args) => Warn(new Msg(key, args));
    protected void Warn(Msg message)
    {
        Notice = message.Encode();
        NoticeFailed = true;
    }
    /// <summary>Runs a source's connection test and reports the outcome, with the provider's diagnostic on failure.</summary>
    protected async Task TestSourceAsync(Acre.Directory.DirectoryService directory, AcreDb db, long id, CancellationToken ct)
    {
        try
        {
            var problem = await directory.TestSourceAsync(id, Actor, ct);
            var source = await db.Sources.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.Name, s.Enabled }).SingleAsync(ct);
            if (problem is not null)
                Warn("notice.source-test-failed", source.Name, problem);
            else
                Tell(source.Enabled ? "notice.source-test-ok-queued" : "notice.source-test-ok-disabled", source.Name);
        }
        catch (UserError error)
        {
            Warn(error.Text);
        }
    }

    protected void Error(string key, params object?[] args) => ModelState.AddModelError(string.Empty, Ui.T(key, args));
    protected void Error(Msg message) => ModelState.AddModelError(string.Empty, Ui.Msg(message));
    protected void Error(UserError error) => Error(error.Text);
}

internal static class AdminInput
{
    internal const int PageSize = 50;

    internal static int Page(int page) => Math.Clamp(page, 1, int.MaxValue / PageSize);
    internal static string SearchPattern(string value) => "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    internal static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class ScheduleInput
{
    public bool Override { get; set; }
    public bool Paused { get; set; }
    [StringLength(1000, ErrorMessage = "val.length"), Display(Name = "field.pause-reason")] public string? PauseReason { get; set; }
    public Recurrence Recurrence { get; set; }
    [Required(ErrorMessage = "val.required"), Display(Name = "field.start")] public DateOnly? Start { get; set; }
    [Required(ErrorMessage = "val.required"), Display(Name = "field.send-time")] public TimeOnly? SendTime { get; set; }
    [Required(ErrorMessage = "val.required"), StringLength(128, ErrorMessage = "val.length"), Display(Name = "field.time-zone")] public string? TimeZone { get; set; }
    public int MonthDay { get; set; }
    public int IntervalDays { get; set; }
    public int ResponseDays { get; set; }
    public int ReminderDays { get; set; }

    internal static ScheduleInput From(ScheduleRule rule, bool isOverride = false, string? pauseReason = null) => new()
    {
        Override = isOverride,
        Paused = pauseReason is not null,
        PauseReason = pauseReason,
        Recurrence = rule.Recurrence,
        Start = rule.Start,
        SendTime = rule.SendTime,
        TimeZone = rule.TimeZone,
        MonthDay = rule.MonthDay,
        IntervalDays = rule.IntervalDays,
        ResponseDays = rule.ResponseDays,
        ReminderDays = rule.ReminderDays
    };

    internal bool TryRule(out ScheduleRule? rule, out Msg? error)
    {
        rule = null;
        error = new Msg("sched.fields");
        if (Start is not { } start || SendTime is not { } time || AdminInput.Optional(TimeZone) is not { } zone)
            return false;

        var candidate = new ScheduleRule(Recurrence, start, time, zone, MonthDay, IntervalDays, ResponseDays, ReminderDays);
        error = Schedule.Validate(candidate);
        if (error is not null)
            return false;
        rule = candidate;
        return true;
    }
}

/// <summary>What the schedule in a form leads to: its next dates, and what saving would start at once.</summary>
public sealed class SchedulePreview
{
    public Forecast? Forecast { get; private init; }
    public Msg? Problem { get; private init; }
    /// <summary>The number of immediate starts the reader has agreed to.</summary>
    public int Confirmed { get; private init; }
    public bool NeedsConsent => Forecast is { } forecast && forecast.Starts > Confirmed;

    internal static async Task<SchedulePreview> ForAsync(ScheduleForecast forecasts, ScheduleInput input, long? groupId, long? folderId,
        int? confirmed, CancellationToken ct)
    {
        ScheduleRule? rule = null;
        // Only the installation-wide schedule has no switch: it always has a rule of its own.
        if ((input.Override || (groupId is null && folderId is null)) && !input.TryRule(out rule, out var error))
            return new SchedulePreview { Problem = error };
        return new SchedulePreview
        {
            Forecast = await forecasts.AfterAsync(new ScheduleChange(groupId, folderId, rule, input.Paused), ct), Confirmed = Math.Max(confirmed ?? 0, 0)
        };
    }
}

public sealed class OwnerChoice
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public required string Source { get; init; }
    public bool SourceEnabled { get; init; }
    public bool Connected { get; init; }
    public ObjectKind Kind { get; init; }
    public bool? Enabled { get; init; }
    public bool Missing { get; init; }
    public bool Foreign { get; init; }

    /// <summary>Resource key of the reason this person cannot be newly assigned, if any.</summary>
    public string? AssignmentProblem => Kind != ObjectKind.User || Missing || Foreign ? "owner.problem.missing"
        : !SourceEnabled ? "owner.problem.source-disabled"
        : !Connected ? "owner.problem.not-synced"
        : Enabled is false ? "owner.problem.disabled"
        : Enabled is null ? "owner.problem.unknown"
        : null;

    public string? Problem => AssignmentProblem ?? (Input.IsMailbox(Address) ? null : "owner.problem.no-address");

    public string Label(Ui ui) => ui.T("owner.label", Name, Source, Id, Problem is { } problem ? ui.T(problem) : Address);
}

public sealed record Ownership(long? UserId, OwnerChoice? User, Folder? FromFolder)
{
    public string Status(Ui ui) => UserId is null ? ui.T("owner.status.unowned")
        : User is null ? ui.T("owner.status.missing")
        : User.Problem is { } problem ? ui.T("owner.status.problem", ui.T(problem))
        : ui.T("owner.status.assigned");

    public string Name(Ui ui) => User?.Label(ui) ?? (UserId is { } id ? ui.T("owner.user-id", id) : ui.T("common.none"));
}

public sealed class Organization
{
    private readonly Dictionary<long, Folder> folders;
    private readonly Dictionary<long, OwnerChoice> owners;

    private Organization(Folder[] folders, Dictionary<long, OwnerChoice> owners)
    {
        Folders = folders;
        this.folders = folders.ToDictionary(f => f.Id);
        this.owners = owners;
    }

    public IReadOnlyList<Folder> Folders { get; }

    internal static async Task<Organization> LoadAsync(AcreDb db, IEnumerable<long?> otherOwners, CancellationToken ct)
    {
        var folders = await db.Folders.AsNoTracking().OrderBy(f => f.Name).ThenBy(f => f.Id).ToArrayAsync(ct);
        var ownerIds = folders.Select(f => f.OwnerId).Concat(otherOwners).OfType<long>().Distinct().ToArray();
        var owners = ownerIds.Length == 0 ? new Dictionary<long, OwnerChoice>() :
            await People(db).Where(p => ownerIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        return new Organization(folders, owners);
    }

    internal static IQueryable<OwnerChoice> People(AcreDb db) =>
        from person in db.Objects.AsNoTracking()
        join source in db.Sources.AsNoTracking() on person.SourceId equals source.Id
        select new OwnerChoice
        {
            Id = person.Id, Name = person.Name, Address = person.Address, Source = source.Name, SourceEnabled = source.Enabled,
            Connected = source.LastSuccessAt != null, Kind = person.Kind, Enabled = person.Enabled, Missing = person.Missing,
            Foreign = person.Foreign
        };

    internal static IQueryable<OwnerChoice> EligiblePeople(AcreDb db) =>
        People(db).Where(p => p.Kind == ObjectKind.User && !p.Missing && !p.Foreign && p.SourceEnabled && p.Connected && p.Enabled == true);

    internal static async Task<OwnerChoice[]> PickAsync(AcreDb db, string? query, CancellationToken ct)
    {
        var people = EligiblePeople(db);
        if (AdminInput.Optional(query) is { } search)
        {
            var pattern = AdminInput.SearchPattern(search);
            people = people.Where(p => EF.Functions.ILike(p.Name, pattern) || EF.Functions.ILike(p.Source, pattern)
                || (p.Address != null && EF.Functions.ILike(p.Address, pattern)));
        }

        return await people.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(AdminInput.PageSize + 1).ToArrayAsync(ct);
    }

    public Folder? Folder(long? id) => id is { } value ? folders.GetValueOrDefault(value) : null;

    public string Path(long? id, Ui ui)
    {
        var names = new Stack<string>();
        while (Folder(id) is { } folder)
        {
            names.Push(folder.Name);
            id = folder.ParentId;
        }

        return names.Count == 0 ? ui.T("folders.root") : string.Join(" / ", names);
    }

    /// <param name="self">For an account: the accounts of the same person, who does not review it.</param>
    public Ownership Owner(long? explicitOwner, long? parentId, IReadOnlySet<long>? self = null)
    {
        if (explicitOwner is { } id && self?.Contains(id) != true)
            return new Ownership(id, owners.GetValueOrDefault(id), null);
        while (Folder(parentId) is { } parent)
        {
            if (parent.OwnerId is { } inherited && self?.Contains(inherited) != true)
                return new Ownership(inherited, owners.GetValueOrDefault(inherited), parent);
            parentId = parent.ParentId;
        }

        return new Ownership(null, null, null);
    }

    internal bool IsDescendantOrSelf(long? candidateId, long ancestorId)
    {
        while (candidateId is { } id)
        {
            if (id == ancestorId)
                return true;
            candidateId = Folder(id)?.ParentId;
        }
        return false;
    }

    /// <summary>The folder that makes this one ignored: itself or the nearest above; null when its groups are reviewed.</summary>
    public Folder? Ignoring(long? id) => FolderInheritance.Ignoring(folders, id);

    internal long[] Ignored() => Folders.Where(f => Ignoring(f.Id) is not null).Select(f => f.Id).ToArray();

    /// <summary>The path for choosing a folder, which says when the groups in it are not reviewed.</summary>
    public string Label(long? id, Ui ui) => Ignoring(id) is null ? Path(id, ui) : ui.T("folders.ignored-label", Path(id, ui));

    internal long[] WithInheritedOwner() => Folders.Where(f => Owner(null, f.Id).UserId is not null).Select(f => f.Id).ToArray();
}

/// <summary>A searchable owner select. Without <paramref name="AllowNone"/> an owner can be replaced but not removed.</summary>
public sealed record OwnerPicker(long? SelectedId, OwnerChoice? Selected, IReadOnlyList<OwnerChoice> Choices, bool AllowNone = true,
    string Id = "ownerId", string Label = "owner.explicit");

/// <summary>The card with the own owner of a group or an account.</summary>
public sealed record ItemOwner(OwnerPicker Picker, string? Query, bool Account = false);

/// <summary>The card with the own schedule of a group or an account, and its pause.</summary>
/// <param name="FolderPath">The folder whose schedule applies without an own one; null for the installation's.</param>
public sealed record ItemSchedule(ScheduleInput Schedule, SchedulePreview Preview, GroupSetting? Setting, string? FolderPath, string PreviewUrl, bool Account = false);

/// <summary>The latest changes as a short list, with a link to the full history under Activity.</summary>
public sealed record ChangeList(Acre.Administration.ChangeRow[] Rows, bool ShowGroup, string MoreLink, string Css = "");

public sealed record SourceInfo
{
    public required long Id { get; init; }
    public required string Name { get; init; }
    public required DirectoryKind Kind { get; init; }
    public required bool Enabled { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public bool SignInsRead { get; init; }
}

/// <summary>A review item with its source and settings: a group, or an account.</summary>
public sealed class GroupRow
{
    public required DirectoryObject Group { get; init; }
    public required SourceInfo Source { get; init; }
    public GroupSetting? Setting { get; init; }
    /// <summary>For an Entra copy of an AD group or account: that one, which is reviewed in its place.</summary>
    public long? LinkedToId { get; init; }
    /// <summary>When someone last signed in to the account; for an AD account also to its Entra copy.</summary>
    public DateTimeOffset? LastSignInAt { get; init; }
}

internal static class AdminQueries
{
    internal static IQueryable<GroupRow> Groups(AcreDb db) => Items(db, ObjectKind.Group, GroupLinks.Query(db));
    internal static IQueryable<GroupRow> Accounts(AcreDb db) => Items(db, ObjectKind.User, AccountLinks.Query(db));

    private static IQueryable<GroupRow> Items(AcreDb db, ObjectKind kind, IQueryable<GroupLink> links)
    {
        var signIns = AccountLinks.SignIns(db);
        return from item in db.Objects.AsNoTracking()
               where item.Kind == kind
               join source in db.Sources.AsNoTracking() on item.SourceId equals source.Id
               join config in db.GroupSettings.AsNoTracking() on item.Id equals config.GroupId into settings
               from config in settings.DefaultIfEmpty()
               select new GroupRow
               {
                   Group = item,
                   Source = new SourceInfo
                   {
                       Id = source.Id, Name = source.Name, Kind = source.Kind,
                       Enabled = source.Enabled, LastSuccessAt = source.LastSuccessAt, SignInsRead = source.SignInsReadAt != null
                   },
                   Setting = config,
                   LinkedToId = links.Where(l => l.CopyId == item.Id).Min(l => (long?)l.OriginalId),
                   // GREATEST ignores a missing date.
                   LastSignInAt = kind == ObjectKind.User
                       ? EF.Functions.Greatest(item.LastSignInAt, signIns.Where(s => s.OriginalId == item.Id).Max(s => s.At)) : null
               };
    }

    /// <summary>The accounts that are reviewed themselves.</summary>
    internal static IQueryable<GroupRow> ReviewedAccounts(AcreDb db, long[] ignored) => Accounts(db).Where(a => !a.Group.Missing && !a.Group.Foreign &&
        a.Group.Enabled != false && a.Source.Enabled && a.LinkedToId == null &&
        (a.Setting == null || a.Setting.FolderId == null || !ignored.Contains(a.Setting.FolderId.Value)));

    /// <summary>Groups or accounts whose reviews go to the fallback mailbox for lack of an owner; ignored ones have no reviews.</summary>
    internal static IQueryable<GroupRow> Unowned(IQueryable<GroupRow> groups, long[] inherited, long[] ignored) =>
        groups.Where(g => (g.Setting == null || g.Setting.FolderId == null || !ignored.Contains(g.Setting.FolderId.Value)) &&
            g.LinkedToId == null && (g.Setting == null || (g.Setting.OwnerId == null &&
            (g.Setting.FolderId == null || !inherited.Contains(g.Setting.FolderId.Value)))));
}
