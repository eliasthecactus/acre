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
    public void Exceptions_source_and_type_narrow_a_rule()
    {
        Assert.Empty(Plan([Rule(1, "APP-*", 10, 1, r => r.Exceptions = "*-TEST\n*-DEV")], Group(1, "APP-A-test")));
        Assert.Equal("2>10/1", Plan([Rule(1, "*", 10, 1, r => r.SourceId = 2)], Group(1, "A"), Group(2, "A", source: 2)));
        Assert.Equal("1>10/1 2>10/1", Plan([Rule(1, "*", 10, 1, r => r.Type = "group")], Group(1, "A"), Group(2, "A", facet: "group"), Group(3, "A", facet: "role")));
    }
}
