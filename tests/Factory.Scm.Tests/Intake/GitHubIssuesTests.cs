using System.Net;
using Factory.Scm.Intake;

namespace Factory.Scm.Tests.Intake;

/// <summary>The issue side of the GitHub adapter against scripted API answers: labelled issues, comments, a new comment.</summary>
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
            $$"""{"id":{{n}},"body":"c{{n}}","user":{"login":"dana","type":"User"},"author_association":"OWNER","created_at":"2026-12-01T10:00:00Z","html_url":"u"}""")) + "]";
        const string comments = Issues + "/12/comments?since=2026-12-01T09%3A30%3A00Z&per_page=100";
        _github.On(HttpMethod.Get, comments + "&page=1", HttpStatusCode.OK, full);
        _github.On(HttpMethod.Get, comments + "&page=2", HttpStatusCode.OK, """
            [{"id":101,"body":"last","user":{"login":"ci","type":"Bot"},"author_association":"NONE","created_at":"2026-12-01T11:00:00Z","html_url":"https://github.com/acme/orders-api/issues/12#issuecomment-101"}]
            """);

        var listed = await _github.Provider().ListCommentsAsync(Repo, 12, new DateTimeOffset(2026, 12, 1, 12, 30, 0, TimeSpan.FromHours(3)), Ct);

        Assert.Equal(101, listed.Count);
        Assert.Equal(new IssueComment(101, "ci", "NONE", true, "last", new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
            "https://github.com/acme/orders-api/issues/12#issuecomment-101"), listed[^1]);
        Assert.False(listed[0].IsBot);
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task Comment_is_posted_with_its_body()
    {
        _github.On(HttpMethod.Post, Issues + "/12/comments", HttpStatusCode.Created, """
            {"id":555,"body":"Hello","user":{"login":"factory-bot","type":"User"},"author_association":"COLLABORATOR","created_at":"2026-12-01T10:00:00Z","html_url":"https://github.com/acme/orders-api/issues/12#issuecomment-555"}
            """);

        var comment = await _github.Provider().AddCommentAsync(Repo, 12, "Hello", Ct);

        Assert.Equal((555L, "COLLABORATOR"), (comment.Id, comment.AuthorAssociation));
        Assert.Equal("Hello", _github.To(HttpMethod.Post, Issues + "/12/comments").Single().Body!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Failed_listing_is_an_scm_error()
    {
        var error = await Assert.ThrowsAsync<ScmException>(() => _github.Provider().ListOpenIssuesAsync(Repo, "factory", Ct));

        Assert.Equal(HttpStatusCode.NotFound, error.Status);
        Assert.Contains("Not Found", error.Message, StringComparison.Ordinal);
    }
}
