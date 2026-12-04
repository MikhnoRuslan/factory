using Factory.Domain.Profiles;

namespace Factory.Domain.Tests;

/// <summary>The branch name of a task (T-047): ticket template, manual name, default, suffix.</summary>
public sealed class TaskBranchesTests
{
    [Theory]
    [InlineData(TaskSource.GitHub, "acme/orders-api#123", "123")]
    [InlineData(TaskSource.Jira, "https://acme.atlassian.net/browse/ABC-123", "ABC-123")]
    [InlineData(TaskSource.Jira, "https://acme.atlassian.net/browse/ABC-123?focusedCommentId=1", "ABC-123")]
    [InlineData(TaskSource.Jira, "ABC-9", "ABC-9")]
    [InlineData(TaskSource.Manual, null, null)]
    [InlineData(TaskSource.GitHub, "acme/orders-api", null)]
    [InlineData(TaskSource.Jira, "https://acme.atlassian.net/browse/", null)]
    public void Ticket_key_comes_from_the_external_reference(TaskSource source, string? reference, string? key) =>
        Assert.Equal(key, TaskBranches.TicketKey(source, reference));

    [Fact]
    public void Each_kind_of_task_gets_its_name()
    {
        Assert.Equal("feature/ABC-1", TaskBranches.Desired(TaskSource.Jira, "https://x.atlassian.net/browse/ABC-1", null, "feature/{key}", 5));
        Assert.Equal("bugfix/gh-7", TaskBranches.Desired(TaskSource.GitHub, "acme/app#7", null, "bugfix/gh-{key}", 5));
        Assert.Equal("fix/login", TaskBranches.Desired(TaskSource.Manual, null, "fix/login", "feature/{key}", 5));
        Assert.Equal("factory/5", TaskBranches.Desired(TaskSource.Manual, null, null, "feature/{key}", 5));
        // A template the profile check would refuse, or a reference without a key, falls back to the default.
        Assert.Equal("factory/5", TaskBranches.Desired(TaskSource.Jira, "https://x.atlassian.net/browse/ABC-1", null, "feature", 5));
        Assert.Equal("factory/5", TaskBranches.Desired(TaskSource.GitHub, "acme/app", null, "feature/{key}", 5));
    }

    [Fact]
    public void Taken_names_get_numbered_suffixes()
    {
        Assert.Equal(["feature/ABC-1", "feature/ABC-1-2", "feature/ABC-1-3"], Enumerable.Range(1, 3).Select(i => TaskBranches.Candidate("feature/ABC-1", i)));
    }

    [Fact]
    public void A_name_is_taken_by_itself_or_a_branch_under_it_and_blocked_by_a_branch_it_would_be_under()
    {
        Assert.Equal(BranchUse.Free, TaskBranches.Use("feature/ABC-1", ["main", "feature/ABC-10", "featurex"]));
        Assert.Equal(BranchUse.Taken, TaskBranches.Use("feature/ABC-1", ["feature/ABC-1"]));
        Assert.Equal(BranchUse.Taken, TaskBranches.Use("feature/ABC-1", ["feature/ABC-1/old"]));
        Assert.Equal(BranchUse.Blocked, TaskBranches.Use("feature/ABC-1", ["feature"]));
    }

    [Theory]
    [InlineData("feature/ABC-1", true)]
    [InlineData("fix/login-form_2", true)]
    [InlineData("", false)]
    [InlineData("-x", false)]
    [InlineData("refs/heads/x", false)]
    [InlineData("HEAD", false)]
    [InlineData("a..b", false)]
    [InlineData("a//b", false)]
    [InlineData("/a", false)]
    [InlineData("a/", false)]
    [InlineData("a.", false)]
    [InlineData("a/.b", false)]
    [InlineData("a.lock", false)]
    [InlineData("a b", false)]
    [InlineData("a~1", false)]
    [InlineData("a^", false)]
    [InlineData("a:b", false)]
    [InlineData("a?", false)]
    [InlineData("a*", false)]
    [InlineData("a[b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a@{b", false)]
    public void Branch_names_follow_git_rules(string name, bool valid) => Assert.Equal(valid, TaskBranches.IsValidName(name));

    [Fact]
    public void Profile_refuses_a_template_without_the_key_or_with_an_invalid_name()
    {
        static IReadOnlyList<ProfileError> Errors(string template) =>
            ProfileLoader.FromYaml($"version: 3\nrelease:\n  branch: \"{template}\"").Errors;

        Assert.Empty(Errors("feature/{key}"));
        Assert.Equal([("release.branch", "branch_template_key")], Errors("feature/x").Select(e => (e.Path, e.Code)));
        Assert.Equal([("release.branch", "branch_template_invalid")], Errors("feature..{key}").Select(e => (e.Path, e.Code)));
        Assert.Equal("feature/{key}", ProfileLoader.FromYaml("version: 2").Profile!.Release.Branch);
    }
}
