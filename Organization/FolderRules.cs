using System.Security.Cryptography;
using System.Text;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Organization;

/// <summary>A group as the dynamic rules see it, with its current placement.</summary>
public sealed record RuleGroup(long Id, string Name, long SourceId, string? Facet, long? OwnerId, long? FolderId, long? RuleId, bool RootPinned)
{
    /// <summary>Placed by hand: rules leave it alone.</summary>
    public bool Fixed => RootPinned || (FolderId is not null && RuleId is null);
}

/// <summary>One group whose placement changes, or whose placement another rule takes over in the same folder.</summary>
public sealed record RuleMove(RuleGroup Group, long? FolderId, long? RuleId)
{
    public bool ChangesFolder => Group.FolderId != FolderId;
    /// <summary>A rule put it in its folder and it would now leave that folder: the case Acre asks about.</summary>
    public bool Leaves => Group.RuleId is not null && ChangesFolder;
}

/// <summary>What a change of the rules would do. <paramref name="Token"/> identifies exactly these moves.</summary>
public sealed record RulePreview(IReadOnlyList<RuleMove> Moves, int FixedMatches, string Token, bool Stale)
{
    public int Leaving => Moves.Count(m => m.Leaves);
}

/// <summary>The confirmation of a preview, and what happens to groups that would leave their folder.</summary>
public sealed record RuleAnswer(string? Token, bool? Keep);

/// <summary>Either applied, with the number of groups that moved and that stayed as fixed, or a preview that needs an answer.</summary>
public sealed record RuleOutcome(RulePreview? Preview, int Moved = 0, int Kept = 0);

public sealed record RuleInput(string? Name, long? FolderId, string? Patterns, string? Exceptions, long? SourceId, string? Type, bool Enabled);

/// <summary>
/// Which folder the dynamic rules give a group. The first rule in the list that matches wins; a group placed by hand is
/// never moved. A rule without a folder (it was deleted) or turned off does nothing.
/// </summary>
public static class FolderRules
{
    public const int MaxPatterns = 50;
    public const int PatternLength = 256;
    public const string Worker = "worker";
    /// <summary>The type of items without a facet, such as groups of a directory; also covers <see cref="Facets.Group"/>.</summary>
    public const string PlainGroup = "group";

    public static bool Active(FolderRule rule) => rule is { Enabled: true, FolderId: not null };

    public static string[] Lines(string? patterns) =>
        patterns?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    public static bool Matches(FolderRule rule, RuleGroup group) =>
        (rule.SourceId is not { } source || source == group.SourceId) &&
        (rule.Type is not { } type || type == (group.Facet ?? PlainGroup)) &&
        Lines(rule.Patterns).Any(p => Like(group.Name, p)) && !Lines(rule.Exceptions).Any(p => Like(group.Name, p));

    /// <summary>
    /// Whether the whole text fits the pattern: * stands for any characters, ? for exactly one; case does not matter.
    /// Runs in at most text times pattern steps, so no pattern can stall a synchronization.
    /// </summary>
    public static bool Like(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, retry = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                retry = t;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                ++p;
                ++t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++retry;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
            ++p;
        return p == pattern.Length;
    }

    /// <summary>The groups whose placement differs from what the rules, in their order, give them.</summary>
    public static List<RuleMove> Plan(IEnumerable<FolderRule> rules, IEnumerable<RuleGroup> groups)
    {
        var active = rules.Where(Active).OrderBy(r => r.Position).ThenBy(r => r.Id).ToArray();
        var moves = new List<RuleMove>();
        foreach (var group in groups)
        {
            if (group.Fixed)
                continue;
            var rule = active.FirstOrDefault(r => Matches(r, group));
            if (rule?.FolderId != group.FolderId || rule?.Id != group.RuleId)
                moves.Add(new RuleMove(group, rule?.FolderId, rule?.Id));
        }
        return moves;
    }

    /// <summary>Every present group, and every other one a rule has placed, so no placement outlives its rule.</summary>
    internal static Task<RuleGroup[]> GroupsAsync(AcreDb db, CancellationToken ct) =>
        (from item in db.Objects.AsNoTracking()
         join setting in db.GroupSettings.AsNoTracking() on item.Id equals setting.GroupId into settings
         from setting in settings.DefaultIfEmpty()
         where (item.Kind == ObjectKind.Group && !item.Missing && !item.Foreign) || setting.FolderRuleId != null
         orderby item.Name, item.Id
         select new RuleGroup(item.Id, item.Name, item.SourceId, item.Facet, setting == null ? null : setting.OwnerId,
             setting == null ? null : setting.FolderId, setting == null ? null : setting.FolderRuleId,
             setting != null && setting.RootPinned)).ToArrayAsync(ct);

    /// <summary>
    /// Brings every placement in line with the saved rules, after a synchronization or when groups become free. Call with
    /// the write lock held and earlier changes saved; saves its own. Returns how many groups changed their folder.
    /// </summary>
    public static async Task<int> ApplyAsync(AcreDb db, AuditLog audit, string actor, CancellationToken ct)
    {
        var rules = await db.FolderRules.AsNoTracking().ToArrayAsync(ct);
        if (rules.Length == 0)
            return 0;
        var moves = Plan(rules, await GroupsAsync(db, ct));
        await PlaceAsync(db, audit, moves, false, actor, ct);
        return moves.Count(m => m.ChangesFolder);
    }

    /// <summary>Writes the moves. With <paramref name="keep"/>, groups that would leave their folder stay there as fixed.</summary>
    internal static async Task PlaceAsync(AcreDb db, AuditLog audit, IReadOnlyCollection<RuleMove> moves, bool keep, string actor, CancellationToken ct)
    {
        foreach (var part in moves.Chunk(1000))
        {
            var ids = part.Select(m => m.Group.Id).ToArray();
            var settings = await db.GroupSettings.Where(g => ids.Contains(g.GroupId)).ToDictionaryAsync(g => g.GroupId, ct);
            foreach (var move in part)
            {
                if (!settings.TryGetValue(move.Group.Id, out var setting))
                    db.GroupSettings.Add(setting = new GroupSetting { GroupId = move.Group.Id });
                if (keep && move.Leaves)
                {
                    setting.FolderRuleId = null;
                    audit.Record(actor, "group.folder.fix", $"group:{move.Group.Id}");
                    continue;
                }
                setting.FolderId = move.FolderId;
                setting.FolderRuleId = move.RuleId;
                if (move.ChangesFolder)
                    audit.Record(actor, "group.move.rule", $"group:{move.Group.Id}");
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A rule that is on but lost its folder is an alert until it gets a new one, is turned off or deleted.</summary>
    internal static Task AlertAsync(AlertService alerts, FolderRule rule, bool deleted, CancellationToken ct) =>
        alerts.SetAsync($"folder-rule:{rule.Id}", !deleted && rule is { Enabled: true, FolderId: null }
            ? new Msg("alert.folder-rule", rule.Name, rule.LostFolder ?? "?") : null, $"/Admin/FolderRules?edit={rule.Id}", ct);

    internal static string Token(IEnumerable<RuleMove> moves)
    {
        var text = new StringBuilder();
        // The rule itself is left out: a new rule has no number until it is saved.
        foreach (var move in moves.OrderBy(m => m.Group.Id))
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{move.Group.Id}:{move.Group.FolderId}:{move.FolderId}:{(move.Leaves ? 1 : 0)};");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary>
/// Changes the dynamic rules. A change that moves groups is first returned as a preview and saved only with an answer to
/// exactly that preview; if the groups changed in between, there is a new preview.
/// </summary>
public sealed class FolderRuleService(AcreDb db, AuditLog audit, AlertService alerts, OwnershipMonitor monitor, WorkerSignal signal)
{
    public const int MaxRules = 200;

    /// <summary>Creates a rule at the end of the list (<paramref name="id"/> null) or changes one.</summary>
    public Task<RuleOutcome> SaveAsync(long? id, RuleInput input, RuleAnswer? answer, string actor, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(input.Name) ? throw new UserError("err.rule-name") : input.Name.Trim();
        if (name.Length > FolderRule.NameLength)
            throw new UserError("err.rule-name-length", FolderRule.NameLength);
        var patterns = Patterns(input.Patterns) ?? throw new UserError("err.rule-pattern");
        var exceptions = Patterns(input.Exceptions);
        var type = string.IsNullOrEmpty(input.Type) ? null : input.Type;
        if (type is not null && !Facets.All.Contains(type))
            throw new UserError("err.rule-type");
        return ChangeAsync(answer, actor, async rules =>
        {
            if (input.FolderId is not { } folder || !await db.Folders.AnyAsync(f => f.Id == folder, ct))
                throw new UserError("err.rule-folder");
            if (input.SourceId is { } source && !await db.Sources.AnyAsync(s => s.Id == source, ct))
                throw new UserError("err.source-missing");
            if (rules.Any(r => r.Id != id && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new UserError("err.rule-duplicate", name);
            FolderRule rule;
            if (id is { } existing)
            {
                rule = Find(rules, existing);
            }
            else
            {
                if (rules.Count >= MaxRules)
                    throw new UserError("err.rule-many", MaxRules);
                rule = new FolderRule { Position = rules.Count == 0 ? 1 : rules.Max(r => r.Position) + 1 };
                db.FolderRules.Add(rule);
                rules.Add(rule);
            }
            rule.Name = name;
            rule.FolderId = folder;
            rule.LostFolder = null;
            rule.Patterns = patterns;
            rule.Exceptions = exceptions;
            rule.SourceId = input.SourceId;
            rule.Type = type;
            rule.Enabled = input.Enabled;
            // Gives a new rule its number; undone with the transaction when only a preview is needed.
            await db.SaveChangesAsync(ct);
            audit.Record(actor, id is null ? "folder.rule.create" : "folder.rule.change", Target(rule));
            return rule;
        }, false, ct);
    }

    public Task<RuleOutcome> EnableAsync(long id, bool enabled, RuleAnswer? answer, string actor, CancellationToken ct) =>
        ChangeAsync(answer, actor, rules =>
        {
            var rule = Find(rules, id);
            if (enabled && rule.FolderId is null)
                throw new UserError("err.rule-folder");
            if (rule.Enabled != enabled)
                audit.Record(actor, enabled ? "folder.rule.enable" : "folder.rule.disable", Target(rule));
            rule.Enabled = enabled;
            return Task.FromResult(rule);
        }, false, ct);

    public Task<RuleOutcome> DeleteAsync(long id, RuleAnswer? answer, string actor, CancellationToken ct) =>
        ChangeAsync(answer, actor, rules =>
        {
            var rule = Find(rules, id);
            rules.Remove(rule);
            audit.Record(actor, "folder.rule.delete", Target(rule));
            return Task.FromResult(rule);
        }, true, ct);

    /// <summary>Moves a rule one place up or down; the first matching rule wins, so this can move groups too.</summary>
    public Task<RuleOutcome> ReorderAsync(long id, bool up, RuleAnswer? answer, string actor, CancellationToken ct) =>
        ChangeAsync(answer, actor, rules =>
        {
            var rule = Find(rules, id);
            var from = rules.IndexOf(rule);
            var to = up ? from - 1 : from + 1;
            if (to >= 0 && to < rules.Count)
            {
                (rules[from], rules[to]) = (rules[to], rules[from]);
                for (var i = 0; i < rules.Count; ++i)
                    rules[i].Position = i + 1;
                audit.Record(actor, "folder.rule.order", Target(rule));
            }
            return Task.FromResult(rule);
        }, false, ct);

    private async Task<RuleOutcome> ChangeAsync(RuleAnswer? answer, string actor, Func<List<FolderRule>, Task<FolderRule>> change, bool delete, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var rules = await db.FolderRules.OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync(ct);
        var rule = await change(rules);
        var groups = await FolderRules.GroupsAsync(db, ct);
        var moves = FolderRules.Plan(rules, groups);
        var visible = moves.Where(m => m.ChangesFolder).ToArray();
        if (visible.Length > 0)
        {
            var token = FolderRules.Token(visible);
            var stale = answer is not null && answer.Token != token;
            if (answer is null || stale || (answer.Keep is null && visible.Any(m => m.Leaves)))
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                var matching = !delete && FolderRules.Active(rule) ? groups.Count(g => g.Fixed && g.FolderId != rule.FolderId && FolderRules.Matches(rule, g)) : 0;
                return new RuleOutcome(new RulePreview(visible, matching, token, stale));
            }
        }
        var keep = answer?.Keep == true;
        await FolderRules.PlaceAsync(db, audit, moves, keep, actor, ct);
        await FolderRules.AlertAsync(alerts, rule, delete, ct);
        if (delete)
            db.FolderRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        if (moves.Count > 0)
        {
            await monitor.SummarizeAsync(ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (moves.Count > 0)
            signal.RequestReconcile();
        var kept = keep ? visible.Count(m => m.Leaves) : 0;
        return new RuleOutcome(null, visible.Length - kept, kept);
    }

    private static FolderRule Find(List<FolderRule> rules, long id) => rules.Find(r => r.Id == id) ?? throw new UserError("err.rule-missing");
    private static string Target(FolderRule rule) => $"rule:{rule.Id} {rule.Name}";

    /// <summary>One pattern per line, trimmed and without repeats; null when there is none.</summary>
    private static string? Patterns(string? value)
    {
        var lines = FolderRules.Lines(value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (lines.Length > FolderRules.MaxPatterns)
            throw new UserError("err.rule-patterns-many", FolderRules.MaxPatterns);
        if (lines.Any(l => l.Length > FolderRules.PatternLength))
            throw new UserError("err.rule-pattern-length", FolderRules.PatternLength);
        return lines.Length == 0 ? null : string.Join('\n', lines);
    }
}
