using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Scm.Intake.Jira;

namespace Factory.Scm.Tests.Intake.Jira;

/// <summary>Jira Cloud's REST v3 as the client calls it (T-013), and the readiness item of a Jira project.</summary>
public sealed class JiraCloudClientTests : IDisposable
{
    private readonly FakeJiraHttp _http = new();

    public void Dispose() => _http.Dispose();

    [Fact]
    public async Task Search_pages_by_token_and_reads_the_description_as_text()
    {
        _http.On(HttpMethod.Post, "/rest/api/3/search/jql", body => body!["nextPageToken"] is null
            ? (HttpStatusCode.OK, """
                {"issues":[{"key":"ORD-7","fields":{"summary":"Export orders","labels":["agent"],"status":{"statusCategory":{"key":"new"}},
                  "description":{"type":"doc","version":1,"content":[{"type":"paragraph","content":[{"type":"text","text":"As CSV."}]}]}}}],
                 "nextPageToken":"p2","isLast":false}
                """)
            : (HttpStatusCode.OK, """{"issues":[{"key":"ORD-8","fields":{"summary":"Import","labels":[],"description":null}}],"isLast":true}"""));

        var issues = await Client().SearchAsync("project = \"ORD\"", 50, TestContext.Current.CancellationToken);

        Assert.Equal(["ORD-7", "ORD-8"], issues.Select(i => i.Key));
        Assert.Equal(("As CSV.", "new", "agent"), (issues[0].Description, issues[0].StatusCategory, issues[0].Labels.Single()));
        var first = _http.Requests[0];
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bot@acme.test:secret")), first.Authorization);
        Assert.Equal("project = \"ORD\"", first.Body!["jql"]!.GetValue<string>());
        Assert.Equal("p2", _http.Requests[1].Body!["nextPageToken"]!.GetValue<string>());
    }

    [Fact]
    public async Task Comments_are_read_with_their_author_and_time()
    {
        _http.On(HttpMethod.Get, "/rest/api/3/issue/ORD-7/comment?orderBy=-created&startAt=0&maxResults=100", HttpStatusCode.OK, """
            {"total":2,"comments":[
              {"id":"10002","author":{"accountId":"a2","displayName":"Automation","accountType":"app"},"created":"2026-12-04T10:16:00.000+0100",
               "body":{"type":"doc","version":1,"content":[{"type":"paragraph","content":[{"type":"text","text":"bot"}]}]}},
              {"id":"10001","author":{"accountId":"a1","displayName":"Dana","accountType":"atlassian"},"created":"2026-12-04T10:15:30.000+0000",
               "body":{"type":"doc","version":1,"content":[{"type":"paragraph","content":[{"type":"text","text":"hi"}]}]}}]}
            """);

        var comments = await Client().ListCommentsAsync("ORD-7", TestContext.Current.CancellationToken);

        Assert.Equal([10001L, 10002L], comments.Select(c => c.Id));
        Assert.Equal(("a1", "Dana", false, "hi"), (comments[0].AuthorAccountId, comments[0].AuthorName, comments[0].IsApp, comments[0].Text));
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 15, 30, TimeSpan.Zero), comments[0].Created);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 16, 0, TimeSpan.FromHours(1)), comments[1].Created);
        Assert.True(comments[1].IsApp);
    }

    [Fact]
    public async Task Labels_change_in_one_edit_and_a_transition_is_found_by_its_target_status()
    {
        _http.On(HttpMethod.Put, "/rest/api/3/issue/ORD-7", HttpStatusCode.NoContent, "");
        _http.On(HttpMethod.Get, "/rest/api/3/issue/ORD-7/transitions", HttpStatusCode.OK,
            """{"transitions":[{"id":"11","name":"Start","to":{"name":"In Progress"}},{"id":"31","name":"Review","to":{"name":"Under Review"}}]}""");
        _http.On(HttpMethod.Post, "/rest/api/3/issue/ORD-7/transitions", HttpStatusCode.NoContent, "");
        var client = Client();

        await client.UpdateLabelsAsync("ORD-7", ["agent-done"], ["agent", "agent-done", "agent-failed"], TestContext.Current.CancellationToken);
        var moved = await client.TransitionToAsync("ORD-7", "under review", TestContext.Current.CancellationToken);

        Assert.Equal("""[{"remove":"agent"},{"remove":"agent-failed"},{"add":"agent-done"}]""",
            _http.Requests[0].Body!["update"]!["labels"]!.ToJsonString());
        Assert.True(moved);
        Assert.Equal("31", _http.Requests[^1].Body!["transition"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Missing_transition_is_false_unless_the_issue_is_there_already()
    {
        _http.On(HttpMethod.Get, "/rest/api/3/issue/ORD-7/transitions", HttpStatusCode.OK, """{"transitions":[]}""");
        _http.On(HttpMethod.Get, "/rest/api/3/issue/ORD-7?fields=status", HttpStatusCode.OK, """{"fields":{"status":{"name":"Open"}}}""");

        Assert.False(await Client().TransitionToAsync("ORD-7", "Under Review", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Without_credentials_the_client_has_no_site_and_calls_fail_with_what_to_set()
    {
        var client = new JiraCloudClient(Microsoft.Extensions.Options.Options.Create(new JiraOptions { Site = "https://acme.atlassian.net" }), _http);

        Assert.Null(client.Site);
        var error = await Assert.ThrowsAsync<JiraException>(() => client.MyselfAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Factory__Jira__Token", error.Message, StringComparison.Ordinal);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Readiness_finds_the_project_and_runs_the_search()
    {
        _http.On(HttpMethod.Get, "/rest/api/3/project/ORD", HttpStatusCode.OK, """{"key":"ORD","name":"Orders"}""");
        _http.On(HttpMethod.Post, "/rest/api/3/search/jql", HttpStatusCode.OK, """{"issues":[],"isLast":true}""");

        var item = Assert.Single(await new JiraReadiness(Client()).CheckAsync(Context("project_key: ORD"), TestContext.Current.CancellationToken));

        Assert.Equal((JiraReadiness.Key, ReadinessStatus.Ok, "jira_project_found", "agent"), (item.Key, item.Status, item.Code, item.Params!["label"]));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "jira_project_missing")]
    [InlineData(HttpStatusCode.Unauthorized, "jira_unauthorized")]
    [InlineData(HttpStatusCode.InternalServerError, "jira_failed")]
    public async Task Readiness_fails_when_the_project_cannot_be_read(HttpStatusCode status, string code)
    {
        _http.On(HttpMethod.Get, "/rest/api/3/project/ORD", status, """{"errorMessages":["no"]}""");

        var item = Assert.Single(await new JiraReadiness(Client()).CheckAsync(Context("project_key: ORD"), TestContext.Current.CancellationToken));

        Assert.Equal((ReadinessStatus.Failed, code), (item.Status, item.Code));
    }

    [Fact]
    public async Task Readiness_without_a_project_key_or_credentials_fails_and_without_jira_says_nothing()
    {
        var unconfigured = new JiraCloudClient(Microsoft.Extensions.Options.Options.Create(new JiraOptions()), _http);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("jira_project_key_missing", Assert.Single(await new JiraReadiness(Client()).CheckAsync(Context("trigger_label: agent"), ct)).Code);
        Assert.Equal("jira_not_configured", Assert.Single(await new JiraReadiness(unconfigured).CheckAsync(Context("project_key: ORD"), ct)).Code);
        Assert.Empty(await new JiraReadiness(Client()).CheckAsync(Context(null), ct));
    }

    private JiraCloudClient Client() => new(Microsoft.Extensions.Options.Options.Create(
        new JiraOptions { Site = "https://acme.atlassian.net", Email = "bot@acme.test", Token = "secret" }), _http);

    private static ReadinessContext Context(string? jira)
    {
        var yaml = jira is null ? "version: 2\ntasks:\n  sources: [manual]\n" : $"version: 2\ntasks:\n  sources: [jira]\n  jira:\n    {jira}\n";
        var profile = ProfileLoader.FromYaml(yaml).Profile!;
        var project = new Project(1, "orders", "#5e6ad2", Domain.Scm.Local, @"C:\work\orders", "main", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        return new ReadinessContext(project, profile, "checkout", "abc1234", "orders-check");
    }

    /// <summary>Jira's API as scripted answers by method and path with query; every request is recorded with its body.</summary>
    private sealed class FakeJiraHttp : HttpMessageHandler, IHttpClientFactory
    {
        private readonly List<(HttpMethod Method, string Path, Func<JsonNode?, (HttpStatusCode, string)> Answer)> _routes = [];

        public List<(HttpMethod Method, string Path, JsonNode? Body, string? Authorization)> Requests { get; } = [];

        public void On(HttpMethod method, string path, HttpStatusCode status, string json) => On(method, path, _ => (status, json));

        public void On(HttpMethod method, string path, Func<JsonNode?, (HttpStatusCode, string)> answer) => _routes.Add((method, path, answer));

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add((request.Method, path, body, request.Headers.Authorization?.ToString()));
            foreach (var route in _routes.Where(r => r.Method == request.Method && r.Path == path))
            {
                var (status, json) = route.Answer(body);
                return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"errorMessages":["Not Found"]}""") };
        }
    }
}
