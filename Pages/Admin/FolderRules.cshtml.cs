using System.Globalization;
using Acre.Administration;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Organization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

/// <summary>
/// The dynamic rules that place review items in folders: the list, the form of one rule, and the preview of a change that
/// moves review items, with the question what happens to those that would leave their folder.
/// </summary>
[Requires(ConsoleRole.Maintainer)]
public sealed class FolderRulesModel(AcreDb db, FolderRuleService service) : AdminPage
{
    /// <summary>Moves listed in the preview; the figures above it always count all.</summary>
    public const int PreviewLimit = 200;

    /// <summary>The rule whose form is open; 0 for a new one.</summary>
    [BindProperty(SupportsGet = true)] public long? Edit { get; set; }
    /// <summary>Preselects the folder of a new rule.</summary>
    [BindProperty(SupportsGet = true)] public long? Folder { get; set; }

    public RuleRow[] Rules { get; private set; } = [];
    public Organization Organization { get; private set; } = null!;
    public SourceInfo[] Sources { get; private set; } = [];
    public RuleForm Form { get; private set; } = new();
    /// <summary>The folder the edited rule lost, if any.</summary>
    public string? LostFolder { get; private set; }
    public PendingChange? Pending { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return BadRequest();
        if (Edit is > 0)
        {
            if (await db.FolderRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == Edit, ct) is not { } rule)
                return NotFound();
            Form = new RuleForm
            {
                Name = rule.Name, FolderId = rule.FolderId, Patterns = rule.Patterns, Exceptions = rule.Exceptions,
                SourceId = rule.SourceId, Type = rule.Type, Enabled = rule.Enabled
            };
        }
        else if (Edit is not null)
        {
            Form = new RuleForm { FolderId = Folder };
        }
        return await ShowAsync(ct);
    }

    public Task<IActionResult> OnPostSaveAsync(RuleForm form, string? token, bool? keep, CancellationToken ct) =>
        ChangeAsync("Save", form, token, keep, answer => service.SaveAsync(Edit is > 0 ? Edit : null, form.Input(), answer, Actor, ct), "notice.rule-saved", ct);

    /// <summary>From the preview back to the form, with what was entered.</summary>
    public Task<IActionResult> OnPostBackAsync(RuleForm form, CancellationToken ct)
    {
        ModelState.Clear();
        Form = form;
        return ShowAsync(ct);
    }

    public Task<IActionResult> OnPostEnableAsync(long id, bool on, string? token, bool? keep, CancellationToken ct) =>
        ChangeAsync("Enable", null, token, keep, answer => service.EnableAsync(id, on, answer, Actor, ct), on ? "notice.rule-on" : "notice.rule-off", ct, id, on);

    public Task<IActionResult> OnPostOrderAsync(long id, bool on, string? token, bool? keep, CancellationToken ct) =>
        ChangeAsync("Order", null, token, keep, answer => service.ReorderAsync(id, on, answer, Actor, ct), "notice.rule-order", ct, id, on);

    public Task<IActionResult> OnPostDeleteAsync(long id, string? token, bool? keep, CancellationToken ct) =>
        ChangeAsync("Delete", null, token, keep, answer => service.DeleteAsync(id, answer, Actor, ct), "notice.rule-deleted", ct, id);

    private async Task<IActionResult> ChangeAsync(string handler, RuleForm? form, string? token, bool? keep, Func<RuleAnswer?, Task<RuleOutcome>> change,
        string notice, CancellationToken ct, long? id = null, bool? on = null)
    {
        if (form is not null)
            Form = form;
        if (!ModelState.IsValid)
            return form is null ? BadRequest() : await ShowAsync(ct);
        try
        {
            var outcome = await change(token is null ? null : new RuleAnswer(token, keep));
            if (outcome.Preview is null)
            {
                Tell(notice, outcome.Moved, outcome.Kept);
                return RedirectToPage(new { edit = (long?)null, folder = (long?)null });
            }
            if (outcome.Preview.Stale)
                Error("err.rule-stale");
            else if (token is not null)
                Error("err.rule-choice");
            Pending = new PendingChange(handler, outcome.Preview, id, on, keep);
        }
        catch (UserError error)
        {
            if (form is null)
            {
                Warn(error.Text);
                return RedirectToPage(new { edit = (long?)null, folder = (long?)null });
            }
            Error(error);
        }
        return await ShowAsync(ct);
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct)
    {
        Organization = await Organization.LoadAsync(db, Pending?.Preview.Moves.Select(m => m.Group.OwnerId) ?? [], ct);
        Sources = await db.Sources.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new SourceInfo { Id = s.Id, Name = s.Name, Kind = s.Kind, Enabled = s.Enabled, LastSuccessAt = s.LastSuccessAt }).ToArrayAsync(ct);
        var rules = await db.FolderRules.AsNoTracking().OrderBy(r => r.Position).ThenBy(r => r.Id).ToArrayAsync(ct);
        if (Edit is > 0)
            LostFolder = rules.FirstOrDefault(r => r.Id == Edit && r.FolderId is null)?.LostFolder;
        if (Edit is null && Pending is null && rules.Length > 0)
        {
            var groups = await Acre.Organization.FolderRules.GroupsAsync(db, ct);
            var placed = groups.Where(g => g.RuleId is not null).CountBy(g => g.RuleId!.Value).ToDictionary();
            Rules = rules.Select(r => new RuleRow(r, placed.GetValueOrDefault(r.Id),
                Acre.Organization.FolderRules.Active(r) ? groups.Count(g => g.Fixed && g.FolderId != r.FolderId && Acre.Organization.FolderRules.Matches(r, g)) : 0)).ToArray();
        }
        if (Pending is { } pending)
        {
            var target = pending.Id ?? (Edit is > 0 ? Edit : null);
            pending.RuleName = Form.Name ?? rules.FirstOrDefault(r => r.Id == target)?.Name ?? "";
            pending.Rows = pending.Preview.Moves.Select(m => new MoveRow(m,
                Organization.Owner(m.Group.OwnerId, m.Group.FolderId), Organization.Owner(m.Group.OwnerId, m.FolderId))).ToArray();
        }
        return Page();
    }

    public sealed class RuleForm
    {
        public string? Name { get; set; }
        public long? FolderId { get; set; }
        public string? Patterns { get; set; }
        public string? Exceptions { get; set; }
        public long? SourceId { get; set; }
        public string? Type { get; set; }
        public bool Enabled { get; set; }

        public RuleForm() => Enabled = true;

        internal RuleInput Input() => new(Name, FolderId, Patterns, Exceptions, SourceId, Type, Enabled);

        /// <summary>The fields as hidden inputs, so the preview can send the same rule again.</summary>
        public IEnumerable<(string Name, string? Value)> Fields() =>
        [
            ("Form.Name", Name), ("Form.FolderId", FolderId?.ToString(CultureInfo.InvariantCulture)), ("Form.Patterns", Patterns),
            ("Form.Exceptions", Exceptions), ("Form.SourceId", SourceId?.ToString(CultureInfo.InvariantCulture)), ("Form.Type", Type),
            ("Form.Enabled", Enabled ? "true" : "false")
        ];
    }

    public sealed record RuleRow(FolderRule Rule, int Placed, int FixedElsewhere);

    public sealed record MoveRow(RuleMove Move, Ownership Before, Ownership After)
    {
        public bool OwnerChanges => Before.UserId != After.UserId;
    }

    /// <summary>A change waiting for its answer; sent again to the same handler.</summary>
    public sealed record PendingChange(string Handler, RulePreview Preview, long? Id, bool? On, bool? Keep)
    {
        public string RuleName { get; set; } = "";
        public MoveRow[] Rows { get; set; } = [];
        public int OwnerChanges => Rows.Count(r => r.OwnerChanges);
        public int WithoutOwner => Rows.Count(r => r.After.UserId is null && r.Before.UserId is not null);
    }
}
