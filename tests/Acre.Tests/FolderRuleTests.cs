using Acre.Data;
using Acre.Organization;
using Xunit;

namespace Acre.Tests;

/// <summary>Which review items a dynamic rule matches and where the rules place them, without a database.</summary>
public sealed class FolderRuleTests
{
    [Theory]
    [InlineData("APP-SAP-Users", "app-sap-*", true)]
    [InlineData("APP-SAP-", "APP-SAP-*", true)]
    [InlineData("XAPP-SAP-Users", "APP-SAP-*", false)]
    [InlineData("APP-SAP-Users", "APP-SAP", false)]
    [InlineData("APP-SAP-Users", "*sap*", true)]
    [InlineData("Team 1", "Team ?", true)]
    [InlineData("Team 12", "Team ?", false)]
    [InlineData("a-b-a-b-c", "*a-b-c", true)]
    [InlineData("Büro", "BÜRO", true)]
    [InlineData("a.c", "a.c", true)]
    [InlineData("abc", "a.c", false)]
    [InlineData("x[1]", "x[1]", true)]
    [InlineData("anything", "**", true)]
    [InlineData("", "?", false)]
    public void Patterns_match_the_whole_name(string name, string pattern, bool expected) => Assert.Equal(expected, FolderRules.Like(name, pattern));

    [Fact]
    public void A_pattern_cannot_stall_a_synchronization()
    {
        var text = new string('a', 5000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(FolderRules.Like(text, string.Concat(Enumerable.Repeat("*a", 100)) + "b"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    private static FolderRule Rule(long id, string patterns, long? folder, int position, Action<FolderRule>? change = null)
    {
        var rule = new FolderRule { Id = id, Name = $"r{id}", Patterns = patterns, FolderId = folder, Position = position };
        change?.Invoke(rule);
        return rule;
    }

    private static RuleGroup Group(long id, string name, long? folder = null, long? rule = null, bool root = false, string? facet = null, long source = 1) =>
        new(id, name, source, facet, null, folder, rule, root);

    private static string Plan(FolderRule[] rules, params RuleGroup[] groups) =>
        FolderRules.Plan(rules, groups).Aggregate("", (text, m) => $"{text}{m.Group.Id}>{m.FolderId}/{m.RuleId} ").TrimEnd();

    [Fact]
    public void The_first_active_rule_wins_and_manual_placements_stay()
    {
        FolderRule[] rules = [Rule(1, "APP-*", 10, 2), Rule(2, "APP-SAP-*", 20, 1), Rule(3, "*", 30, 0, r => r.Enabled = false), Rule(4, "*", null, 0)];
        Assert.Equal("1>20/2 2>10/1", Plan(rules, Group(1, "APP-SAP-A"), Group(2, "APP-X"), Group(3, "Other"),
            Group(4, "APP-Y", folder: 99), Group(5, "APP-Z", root: true), Group(6, "APP-OK", folder: 10, rule: 1)));
        // A renamed item that no longer matches goes to the root; one whose rule is off or lost too.
        Assert.Equal("1>/ 2>/", Plan(rules, Group(1, "Other", folder: 10, rule: 1), Group(2, "Other", folder: 30, rule: 3)));
    }

    [Fact]
    public void Rules_for_accounts_match_either_name_and_leave_groups_alone()
    {
        static RuleGroup Account(long id, string name, string? login, long? folder = null) => new(id, name, 1, null, null, folder, null, false, true, login);
        FolderRule[] rules = [Rule(1, "svc-*", 10, 0, r => { r.Target = RuleTarget.Accounts; r.Exceptions = "x-*"; }), Rule(2, "*", 20, 1)];
        Assert.Equal("1>10/1 2>10/1 6>20/2", Plan(rules, Account(1, "svc-backup", null), Account(2, "Backup", "SVC-backup@corp.test"),
            Account(3, "Kim", "kim@corp.test"), Account(4, "svc-x", "x-test@corp.test"), Account(5, "svc-y", null, folder: 99), Group(6, "svc-group")));
    }

    [Theory]
    [InlineData("\U0001F6CF\uFE0F12345_A-Projekt", true)]
    [InlineData("X \U0001F6CF12345_-projekt alt", true)]
    [InlineData("\U0001F6CF\uFE0F1234_A-Projekt", false)]
    [InlineData("\U0001F6CF\uFE0F12345_AB-Projekt", false)]
    [InlineData("12345_A-Projekt", false)]
    public void Regular_expressions_match_anywhere_and_emoji_with_or_without_their_colour_sign(string name, bool expected)
    {
        var rule = Rule(1, "\U0001F6CF\uFE0F\\d{5}_.?-Projekt", 10, 1, r => r.UseRegex = true);
        Assert.Equal(expected, new RuleMatcher(rule).Matches(Group(1, name)));
    }

    [Theory]
    [InlineData("(a", "err.rule-regex")]
    [InlineData("(?=a)b", "err.rule-regex-unsupported")]
    [InlineData("(a)\\1", "err.rule-regex-unsupported")]
    [InlineData("(a{1000}){1000}", "err.rule-regex-unsupported")]
    public void Unusable_expressions_are_explained(string pattern, string error) =>
        Assert.Equal(error, Assert.Throws<Acre.Infrastructure.UserError>(() => new RuleMatcher(Rule(1, pattern, 10, 1, r => r.UseRegex = true))).Text.Key);

    [Fact]
    public void Patterns_that_differ_only_in_case_are_two_expressions()
    {
        Assert.Equal("\\d\n\\D", FolderRuleService.Patterns("\\d\n\\D\n\\d", true));
        Assert.Equal("app-*", FolderRuleService.Patterns("app-*\nAPP-*", false));
    }

    [Fact]
    public void A_test_marks_what_is_new_placed_fixed_or_taken_by_a_rule_further_up()
    {
        FolderRule[] rules = [Rule(1, "APP-SAP-*", 10, 1), Rule(2, "APP-*", 20, 2, r => r.Exceptions = "*-TEST"), Rule(3, "*", 30, 3), Rule(4, "APP-X", 40, 0, r => r.Enabled = false)];
        RuleGroup[] groups = [Group(1, "APP-SAP-A"), Group(2, "APP-B", folder: 20, rule: 2), Group(3, "APP-C", folder: 99), Group(4, "APP-X"), Group(5, "APP-TEST"), Group(6, "Other")];
        string Fits(FolderRule rule) => string.Join(' ', FolderRules.Test(rule, rules, groups, null).Hits.Select(h => $"{h.Group.Id}:{h.Fit}{h.TakenBy?.Id}"));
        Assert.Equal("1:Taken1 2:Placed 3:Fixed 4:New", Fits(rules[1]));
        // A new rule comes last, and a rule that is off is tried as if it were on.
        Assert.Equal("6:Taken3", Fits(Rule(0, "Oth*", 50, int.MaxValue)));
        Assert.Equal("4:New", Fits(rules[3]));

        NameResult Name(string name) => FolderRules.Test(rules[1], rules, [], name).Name!;
        Assert.Equal((true, "APP-*", null, null), (Name("app-new").Fits, Name("app-new").Pattern, Name("app-new").Exception, Name("app-new").TakenBy));
        Assert.Equal((false, "*-TEST"), (Name(" APP-1-TEST ").Fits, Name("APP-1-TEST").Exception));
        Assert.Equal(1, Name("APP-SAP-1").TakenBy!.Id);
        Assert.Null(Name("Other").Pattern);
    }

    [Fact]
    public void Exceptions_source_and_type_narrow_a_rule()
    {
        Assert.Empty(Plan([Rule(1, "APP-*", 10, 1, r => r.Exceptions = "*-TEST\n*-DEV")], Group(1, "APP-A-test")));
        Assert.Equal("2>10/1", Plan([Rule(1, "*", 10, 1, r => r.SourceId = 2)], Group(1, "A"), Group(2, "A", source: 2)));
        Assert.Equal("1>10/1 2>10/1", Plan([Rule(1, "*", 10, 1, r => r.Type = "group")], Group(1, "A"), Group(2, "A", facet: "group"), Group(3, "A", facet: "role")));
    }
}
