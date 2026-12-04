using System.Net;
using Factory.Scm.Intake;

namespace Factory.Scm.Tests.Intake;

/// <summary>The issue side of the GitHub adapter against scripted API answers: labelled issues and label edits.</summary>
public sealed class GitHubIssuesTests : IDisposable
{
    private const string Issues = "/repos/acme/orders-api/issues";

    private static readonly ScmRepository Repo = new("acme", "orders-api");

    private readonly FakeGitHub _github = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _github.Dispose();

    [Fact]
    public async Task Open_issues_with_the_label_are_listed_without_pull_requests()
    {
        _github.On(HttpMethod.Get, Issues + "?state=open&labels=factory%20ready&sort=created&direction=asc&per_page=100&page=1", HttpStatusCode.OK, """
            [{"number":12,"title":"Export orders","body":"As CSV","user":{"login":"dana"},"html_url":"https://github.com/acme/orders-api/issues/12"},
             {"number":13,"title":"A pull request","body":null,"user":{"login":"dana"},"html_url":"https://github.com/acme/orders-api/pull/13","pull_request":{}},
             {"number":14,"title":"No body","body":null,"user":{"login":"lee"},"html_url":"https://github.com/acme/orders-api/issues/14"}]
            """);

        var issues = await _github.Provider().ListOpenIssuesAsync(Repo, "factory ready", Ct);

        Assert.Equal(
            [new Issue(12, "Export orders", "As CSV", "dana", "https://github.com/acme/orders-api/issues/12"),
             new Issue(14, "No body", "", "lee", "https://github.com/acme/orders-api/issues/14")],
            issues);
        Assert.Equal("Bearer secret-token", _github.Requests[0].Authorization);
    }

    [Fact]
    public async Task Full_pages_are_followed_until_a_short_one()
    {
        var full = "[" + string.Join(",", Enumerable.Range(1, 100).Select(n =>
            $$"""{"number":{{n}},"title":"t{{n}}","body":"","user":{"login":"dana"},"html_url":"u"}""")) + "]";
        const string listing = Issues + "?state=open&labels=agent&sort=created&direction=asc&per_page=100";
        _github.On(HttpMethod.Get, listing + "&page=1", HttpStatusCode.OK, full);
        _github.On(HttpMethod.Get, listing + "&page=2", HttpStatusCode.OK, """
            [{"number":101,"title":"last","body":"","user":{"login":"lee"},"html_url":"https://github.com/acme/orders-api/issues/101"}]
            """);

        var listed = await _github.Provider().ListOpenIssuesAsync(Repo, "agent", Ct);

        Assert.Equal(101, listed.Count);
        Assert.Equal(101, listed[^1].Number);
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task Labels_come_off_one_by_one_and_go_on_in_one_request()
    {
        _github.On(HttpMethod.Delete, Issues + "/12/labels/agent", HttpStatusCode.OK, "[]");
        _github.On(HttpMethod.Post, Issues + "/12/labels", HttpStatusCode.OK, """[{"name":"agent-question"}]""");

        // agent-done is not on the issue: GitHub answers 404, which is fine; agent-question is added, not removed.
        await _github.Provider().UpdateLabelsAsync(Repo, 12, ["agent-question"], ["agent", "agent-done", "agent-question"], Ct);

        Assert.Single(_github.To(HttpMethod.Delete, Issues + "/12/labels/agent"));
        Assert.Single(_github.To(HttpMethod.Delete, Issues + "/12/labels/agent-done"));
        Assert.Empty(_github.To(HttpMethod.Delete, Issues + "/12/labels/agent-question"));
        var added = _github.To(HttpMethod.Post, Issues + "/12/labels").Single().Body!["labels"]!.AsArray();
        Assert.Equal(["agent-question"], added.Select(l => l!.GetValue<string>()));
    }

    [Fact]
    public async Task Label_the_repository_lacks_is_created_and_added_again()
    {
        var created = false;
        _github.On(HttpMethod.Post, "/repos/acme/orders-api/labels", _ =>
        {
            created = true;
            return (HttpStatusCode.Created, """{"name":"agent-done"}""");
        });
        _github.On(HttpMethod.Post, Issues + "/12/labels", _ => (HttpStatusCode.OK, created ? """[{"name":"agent-done"}]""" : "[]"));

        await _github.Provider().UpdateLabelsAsync(Repo, 12, ["agent-done"], [], Ct);

        Assert.Equal(2, _github.To(HttpMethod.Post, Issues + "/12/labels").Count());
        Assert.Equal("agent-done", _github.To(HttpMethod.Post, "/repos/acme/orders-api/labels").Single().Body!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Label_github_does_not_put_on_is_an_scm_error()
    {
        _github.On(HttpMethod.Post, "/repos/acme/orders-api/labels", HttpStatusCode.UnprocessableEntity, """{"message":"Validation Failed"}""");
        _github.On(HttpMethod.Post, Issues + "/12/labels", HttpStatusCode.OK, "[]");

        await Assert.ThrowsAsync<ScmException>(() => _github.Provider().UpdateLabelsAsync(Repo, 12, ["agent-done"], [], Ct));
    }

    [Fact]
    public async Task Label_edit_that_github_refuses_is_an_scm_error()
    {
        _github.On(HttpMethod.Delete, Issues + "/12/labels/agent", HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""");

        var error = await Assert.ThrowsAsync<ScmException>(() => _github.Provider().UpdateLabelsAsync(Repo, 12, [], ["agent"], Ct));

        Assert.Equal(HttpStatusCode.Forbidden, error.Status);
    }

    [Fact]
    public async Task Failed_listing_is_an_scm_error()
    {
        var error = await Assert.ThrowsAsync<ScmException>(() => _github.Provider().ListOpenIssuesAsync(Repo, "factory", Ct));

        Assert.Equal(HttpStatusCode.NotFound, error.Status);
        Assert.Contains("Not Found", error.Message, StringComparison.Ordinal);
    }
}
