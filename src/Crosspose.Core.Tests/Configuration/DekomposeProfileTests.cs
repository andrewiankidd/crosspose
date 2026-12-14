using Crosspose.Core.Configuration;

namespace Crosspose.Core.Tests.Configuration;

public class DekomposeProfileTests
{
    private static DekomposeRuleSet Rule(string match, string? profile = null) => new() { Match = match, Profile = profile };

    [Fact]
    public void NoProfileSelected_KeepsOnlyUnprofiledRuleSets()
    {
        var rules = new[] { Rule("a"), Rule("b", "external-sql") };

        var selected = DekomposeRuleSet.SelectProfile(rules, null);

        Assert.Equal(new[] { "a" }, selected.Select(r => r.Match));
    }

    [Fact]
    public void ProfileSelected_KeepsUnprofiledAndMatchingRuleSetsInOrder()
    {
        var rules = new[] { Rule("a"), Rule("b", "External-SQL"), Rule("c", "other") };

        var selected = DekomposeRuleSet.SelectProfile(rules, "external-sql");

        Assert.Equal(new[] { "a", "b" }, selected.Select(r => r.Match));
    }

    [Fact]
    public void Merge_KeepsBaseAndProfiledRuleSetsWithTheSameMatch()
    {
        var destination = new List<DekomposeRuleSet>();

        DekomposeRuleSet.Merge(destination, new[] { Rule("*platform"), Rule("*platform", "external-sql") });

        Assert.Equal(2, destination.Count);
    }

    [Fact]
    public void Merge_ReplacesRuleSetWithTheSameMatchAndProfile()
    {
        var destination = new List<DekomposeRuleSet> { Rule("*platform", "external-sql") };
        var replacement = Rule("*platform", "EXTERNAL-SQL");

        DekomposeRuleSet.Merge(destination, new[] { replacement });

        Assert.Single(destination);
        Assert.Same(replacement, destination[0]);
    }
}
