using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class CommitRuleTests
{
    [Theory]
    [InlineData("{branch}: .+", "feature/ABC-12", "ABC-12: Add it", true)]
    [InlineData("{branch}: .+", "feature/ABC-12", "  ABC-12: Add it\n\nMore", true)]
    [InlineData("{branch}: .+", "feature/ABC-12", "ABC-12:", false)]
    [InlineData("{branch}: .+", "feature/ABC-12", "abc-12: Add it", false)]
    [InlineData("{branch}: .+", "feature/ABC-12", "Add it\nABC-12: x", false)] // only the first line counts
    [InlineData("{branch}: .+", "users/joe/ABC-12", "ABC-12: Add it", true)]
    [InlineData("{branch}: .+", "fix/a.b", "axb: Add it", false)] // the branch is text, not a pattern
    [InlineData("{branch}: .+", "master", "master: Add it", true)]
    [InlineData("{branch}: .+", null, "Anything", true)] // no branch: the rule does not apply
    [InlineData("[A-Z]+-\\d+ ", null, "Anything", false)]
    [InlineData("feat|fix", "x", "fix it", true)]
    [InlineData("feat|fix", "x", "a fix", false)]
    [InlineData("Add$", "x", "Add it", false)]
    [InlineData("", "x", "Anything", true)]
    [InlineData("(", "x", "Anything", true)] // broken, e.g. edited by hand
    [InlineData("(a+)+$", "x", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", true)] // would take forever
    public void Messages_are_checked(string pattern, string? branch, string message, bool ok) =>
        Assert.Equal(ok, new CommitRule(pattern).IsMatch(message, branch));

    [Theory]
    [InlineData("{branch}: .+", "ABC-12: ")]
    [InlineData("^{branch} - ", "ABC-12 - ")]
    [InlineData(@"\[{branch}\] \w+", "[ABC-12] ")]
    [InlineData("{branch}:? .+", "ABC-12")]
    [InlineData("({branch})?x", "")]
    [InlineData("{branch}*x", "")]
    [InlineData("feat|fix", "")]
    [InlineData(@"\d+", "")]
    [InlineData("", "")]
    public void The_fixed_start_can_be_filled_in(string pattern, string start)
    {
        Assert.Equal(start, new CommitRule(pattern).FixedStart("feature/ABC-12"));
        if (pattern.Contains("{branch}")) Assert.Equal("", new CommitRule(pattern).FixedStart(null));
    }

    [Fact]
    public void A_broken_pattern_is_reported()
    {
        Assert.StartsWith("This pattern does not work", new CommitRule("({branch}").Problem());
        Assert.Null(new CommitRule("{branch}: .+").Problem());
        Assert.Null(new CommitRule("").Problem());
    }
}
