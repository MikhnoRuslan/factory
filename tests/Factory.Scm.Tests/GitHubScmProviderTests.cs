using System.Net;
using System.Text;
using Factory.Scm.GitHub;

namespace Factory.Scm.Tests;

/// <summary>The GitHub adapter against scripted API answers: URLs, git credentials, pull requests, reviewers, merge.</summary>
public sealed class GitHubScmProviderTests : IDisposable
{
    private const string Pulls = "/repos/acme/orders-api/pulls";
    private const string FromTask = Pulls + "?state=all&head=acme%3Afactory%2F7&base=main&per_page=30";

    private static readonly ScmRepository Repo = new("acme", "orders-api");

    private static readonly PullRequestDraft Draft = new("factory/7", "abc", "main", "Add order export", "Accepted by the factory.");

    private readonly FakeGitHub _github = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _github.Dispose();

    [Theory]
    [InlineData("https://github.com/acme/orders-api.git")]
    [InlineData("https://github.com/acme/orders-api")]
    [InlineData("https://github.com/acme/orders-api/")]
    [InlineData("https://ci-bot@github.com/acme/orders-api.git")]
    [InlineData("git@github.com:acme/orders-api.git")]
    [InlineData("ssh://git@github.com/acme/orders-api.git")]
    [InlineData("https://GitHub.com/acme/orders-api.git")]
    public void Repository_is_read_from_https_and_ssh_urls(string url)
    {
        Assert.Equal(Repo, _github.Provider().ParseRepository(url));
    }

    [Theory]
    [InlineData("https://gitlab.com/acme/orders-api.git")]
    [InlineData("https://github.com/acme")]
    [InlineData("https://github.com/acme/orders-api/tree/main")]
    [InlineData("https://github.com/acme/..")]
    [InlineData("C:/repos/orders-api")]
    public void Url_that_is_not_a_github_repository_is_rejected(string url)
    {
        Assert.Throws<ScmException>(() => _github.Provider().ParseRepository(url));
    }

    [Fact]
    public void Enterprise_host_is_served_with_its_own_api()
    {
        var provider = _github.Provider(new GitHubOptions { Host = "git.example.com", ApiUrl = "https://git.example.com/api/v3", Token = "t" });

        Assert.Equal(Repo, provider.ParseRepository("https://git.example.com/acme/orders-api.git"));
        Assert.Throws<ScmException>(() => provider.ParseRepository("https://github.com/acme/orders-api.git"));
    }

    [Fact]
    public void Git_gets_the_token_as_a_header_scoped_to_the_host()
    {
        var config = _github.Provider().GitConfig("https://github.com/acme/orders-api.git");

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:secret-token"));
        Assert.Equal(KeyValuePair.Create("http.https://github.com/.extraheader", "AUTHORIZATION: basic " + basic), Assert.Single(config!));
    }

    [Fact]
    public void Header_of_a_host_on_another_port_names_the_port()
    {
        var provider = _github.Provider(new GitHubOptions { Host = "git.example.com", ApiUrl = "https://git.example.com/api/v3", Token = "t" });

        var config = provider.GitConfig("https://git.example.com:8443/acme/orders-api.git");

        Assert.Equal("http.https://git.example.com:8443/.extraheader", Assert.Single(config!).Key);
    }

    [Fact]
    public void Url_with_a_password_is_refused_without_repeating_it()
    {
        var error = Assert.Throws<ScmException>(() => _github.Provider().ParseRepository("https://bot:ghp_secret@github.com/acme/orders-api.git"));

        Assert.DoesNotContain("ghp_secret", error.Message, StringComparison.Ordinal);
        Assert.Contains("password", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("git@github.com:acme/orders-api.git", "secret-token")]
    [InlineData("https://gitlab.com/acme/orders-api.git", "secret-token")]
    [InlineData("http://github.com/acme/orders-api.git", "secret-token")]
    [InlineData("https://github.com/acme/orders-api.git", null)]
    [InlineData("https://github.com/acme/orders-api.git", " ")]
    public void Git_gets_no_token_for_ssh_other_hosts_plain_http_or_without_one(string url, string? token)
    {
        Assert.Null(_github.Provider(FakeGitHub.Options(token)).GitConfig(url));
    }

    [Fact]
    public async Task Api_without_a_token_fails_with_a_hint_and_sends_nothing()
    {
        var error = await Assert.ThrowsAsync<ScmException>(() => _github.Provider(FakeGitHub.Options(null)).GetPullRequestAsync(Repo, 1, Ct));

        Assert.Contains("Factory__Scm__GitHub__Token", error.Message, StringComparison.Ordinal);
        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task Pull_request_is_opened_from_the_task_branch_into_the_default_branch()
    {
        _github.On(HttpMethod.Get, FromTask, HttpStatusCode.OK, "[]")
            .On(HttpMethod.Post, Pulls, HttpStatusCode.Created, FakeGitHub.PullJson(12));

        var pull = await _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct);

        Assert.Equal(new PullRequest(12, "https://github.com/acme/orders-api/pull/12", PullRequestState.Open, "abc"), pull);
        var body = Assert.Single(_github.To(HttpMethod.Post, Pulls)).Body!;
        Assert.Equal(("factory/7", "main", "Add order export", "Accepted by the factory."),
            (body["head"]!.GetValue<string>(), body["base"]!.GetValue<string>(), body["title"]!.GetValue<string>(), body["body"]!.GetValue<string>()));
        Assert.All(_github.Requests, r => Assert.Equal("Bearer secret-token", r.Authorization));
    }

    [Fact]
    public async Task Publishing_again_updates_the_open_pull_request_instead_of_opening_another()
    {
        _github.On(HttpMethod.Get, FromTask, HttpStatusCode.OK, $"[{FakeGitHub.PullJson(12)}]")
            .On(HttpMethod.Patch, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12, sha: "def"));

        var pull = await _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct);

        Assert.Equal((12, "def"), (pull.Number, pull.HeadCommit));
        Assert.Empty(_github.To(HttpMethod.Post, Pulls));
        Assert.Equal("Add order export", Assert.Single(_github.To(HttpMethod.Patch, Pulls + "/12")).Body!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pull_request_opened_by_someone_else_in_between_is_updated()
    {
        var lookups = 0;
        _github.On(HttpMethod.Get, FromTask, _ => (HttpStatusCode.OK, ++lookups == 1 ? "[]" : $"[{FakeGitHub.PullJson(13)}]"))
            .On(HttpMethod.Post, Pulls, HttpStatusCode.UnprocessableEntity, """{"message":"Validation Failed","errors":[{"message":"A pull request already exists for acme:factory/7."}]}""")
            .On(HttpMethod.Patch, Pulls + "/13", HttpStatusCode.OK, FakeGitHub.PullJson(13));

        var pull = await _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct);

        Assert.Equal(13, pull.Number);
    }

    [Fact]
    public async Task Pull_request_already_merged_at_the_same_head_is_returned_instead_of_a_new_one()
    {
        var merged = FakeGitHub.PullJson(11, "closed", sha: "abc").Replace("\"merged\":false", "\"merged_at\":\"2026-12-01T10:00:00Z\"", StringComparison.Ordinal);
        _github.On(HttpMethod.Get, FromTask, HttpStatusCode.OK, $"[{merged}]");

        var pull = await _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct);

        Assert.Equal((11, PullRequestState.Merged), (pull.Number, pull.State));
        Assert.Single(_github.Requests);
    }

    [Fact]
    public async Task Closed_or_merged_pull_request_of_another_head_does_not_count()
    {
        var mergedOther = FakeGitHub.PullJson(11, "closed", sha: "old").Replace("\"merged\":false", "\"merged_at\":\"2026-12-01T10:00:00Z\"", StringComparison.Ordinal);
        _github.On(HttpMethod.Get, FromTask, HttpStatusCode.OK, $"[{mergedOther},{FakeGitHub.PullJson(10, "closed")}]")
            .On(HttpMethod.Post, Pulls, HttpStatusCode.Created, FakeGitHub.PullJson(12));

        var pull = await _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct);

        Assert.Equal(12, pull.Number);
    }

    [Fact]
    public async Task Refused_pull_request_fails_with_githubs_reasons()
    {
        _github.On(HttpMethod.Get, FromTask, HttpStatusCode.OK, "[]")
            .On(HttpMethod.Post, Pulls, HttpStatusCode.UnprocessableEntity, """{"message":"Validation Failed","errors":[{"resource":"PullRequest","code":"invalid","field":"base"}]}""");

        var error = await Assert.ThrowsAsync<ScmException>(() => _github.Provider().OpenPullRequestAsync(Repo, Draft, Ct));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.Status);
        Assert.Contains("Validation Failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("base: invalid", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reviewers_are_split_into_users_and_teams_of_the_owner()
    {
        _github.On(HttpMethod.Post, Pulls + "/12/requested_reviewers", HttpStatusCode.Created, FakeGitHub.PullJson(12));

        await _github.Provider().RequestReviewersAsync(Repo, 12, ["alice", "@bob", "acme/backend", "@ACME/qa"], Ct);

        var body = Assert.Single(_github.Requests).Body!;
        Assert.Equal(["alice", "bob"], body["reviewers"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(["backend", "qa"], body["team_reviewers"]!.AsArray().Select(r => r!.GetValue<string>()));
    }

    [Fact]
    public async Task No_reviewers_means_no_request_and_a_foreign_team_is_refused()
    {
        var provider = _github.Provider();

        await provider.RequestReviewersAsync(Repo, 12, [], Ct);
        await Assert.ThrowsAsync<ScmException>(() => provider.RequestReviewersAsync(Repo, 12, ["other-org/backend"], Ct));

        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task Merge_merges_only_the_accepted_head_with_the_configured_method()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.OK, """{"merged":true,"sha":"m1"}""");

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Merged, result.Outcome);
        var body = Assert.Single(_github.To(HttpMethod.Put, Pulls + "/12/merge")).Body!;
        Assert.Equal(("squash", "abc"), (body["merge_method"]!.GetValue<string>(), body["sha"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Auto_merge_an_earlier_attempt_turned_on_is_queued_without_merging_again()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12).Replace("\"node_id\"", "\"auto_merge\":{\"merge_method\":\"squash\"},\"node_id\"", StringComparison.Ordinal));

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Queued, result.Outcome);
        Assert.Empty(_github.To(HttpMethod.Put, Pulls + "/12/merge"));
    }

    [Fact]
    public async Task Merge_sends_the_commit_title_and_message()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.OK, """{"merged":true}""");

        await _github.Provider().MergeAsync(Repo, 12, "abc", new MergeCommit("ABC-1: Add export", "New:\n- Export"), Ct);

        var body = Assert.Single(_github.To(HttpMethod.Put, Pulls + "/12/merge")).Body!;
        Assert.Equal(("ABC-1: Add export", "New:\n- Export"), (body["commit_title"]!.GetValue<string>(), body["commit_message"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Merge_of_a_moved_head_is_blocked()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12, sha: "other"))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.Conflict, """{"message":"Head branch was modified. Review and try the merge again."}""");

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Blocked, result.Outcome);
        Assert.Contains("Head branch was modified", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pull_request_waiting_for_required_checks_is_queued_with_githubs_auto_merge()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.MethodNotAllowed, """{"message":"Required status check \"build\" is expected."}""")
            .On(HttpMethod.Post, "/graphql", HttpStatusCode.OK, """{"data":{"enablePullRequestAutoMerge":{"pullRequest":{"number":12}}}}""");

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Queued, result.Outcome);
        var variables = Assert.Single(_github.To(HttpMethod.Post, "/graphql")).Body!["variables"]!;
        Assert.Equal(("PR_12", "SQUASH", "abc"),
            (variables["id"]!.GetValue<string>(), variables["method"]!.GetValue<string>(), variables["head"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Pull_request_that_github_will_not_auto_merge_is_blocked_with_both_reasons()
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.MethodNotAllowed, """{"message":"At least 1 approving review is required."}""")
            .On(HttpMethod.Post, "/graphql", HttpStatusCode.OK, """{"errors":[{"message":"Auto merge is not allowed for this repository"}]}""");

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Blocked, result.Outcome);
        Assert.Contains("approving review", result.Detail, StringComparison.Ordinal);
        Assert.Contains("Auto merge is not allowed", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enterprise_graphql_endpoint_sits_next_to_the_rest_api()
    {
        _github.On(HttpMethod.Get, "/api/v3" + Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, "/api/v3" + Pulls + "/12/merge", HttpStatusCode.MethodNotAllowed, """{"message":"Required status check \"build\" is expected."}""")
            .On(HttpMethod.Post, "/api/graphql", HttpStatusCode.OK, """{"data":{"enablePullRequestAutoMerge":{"pullRequest":{"number":12}}}}""");
        var provider = _github.Provider(new GitHubOptions { Host = "git.example.com", ApiUrl = "https://git.example.com/api/v3/", Token = "t" });

        var result = await provider.MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Queued, result.Outcome);
    }

    [Theory]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":{"enablePullRequestAutoMerge":null}}""")]
    [InlineData("<html>Sign in</html>")]
    public async Task Auto_merge_that_github_did_not_confirm_is_blocked(string answer)
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12))
            .On(HttpMethod.Put, Pulls + "/12/merge", HttpStatusCode.MethodNotAllowed, """{"message":"Required status check \"build\" is expected."}""")
            .On(HttpMethod.Post, "/graphql", HttpStatusCode.OK, answer);

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(MergeOutcome.Blocked, result.Outcome);
    }

    [Theory]
    [InlineData("closed", true, MergeOutcome.Merged)]
    [InlineData("closed", false, MergeOutcome.Blocked)]
    public async Task Merged_or_closed_pull_request_is_not_merged_again(string state, bool merged, MergeOutcome expected)
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12, state, merged));

        var result = await _github.Provider().MergeAsync(Repo, 12, "abc", null, Ct);

        Assert.Equal(expected, result.Outcome);
        Assert.Empty(_github.To(HttpMethod.Put, Pulls + "/12/merge"));
    }

    [Theory]
    [InlineData("open", false, PullRequestState.Open)]
    [InlineData("closed", false, PullRequestState.Closed)]
    [InlineData("closed", true, PullRequestState.Merged)]
    public async Task Pull_request_state_is_read(string state, bool merged, PullRequestState expected)
    {
        _github.On(HttpMethod.Get, Pulls + "/12", HttpStatusCode.OK, FakeGitHub.PullJson(12, state, merged));

        Assert.Equal(expected, (await _github.Provider().GetPullRequestAsync(Repo, 12, Ct)).State);
    }
}
