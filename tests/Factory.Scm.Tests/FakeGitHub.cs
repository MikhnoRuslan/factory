using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Scm.GitHub;

namespace Factory.Scm.Tests;

/// <summary>
/// GitHub's API as scripted answers: each request is matched by method and path (with query) against the routes in
/// the order they were added, the first match answers. Every request is recorded with its body.
/// </summary>
public sealed class FakeGitHub : HttpMessageHandler, IHttpClientFactory
{
    private readonly List<(HttpMethod Method, string Path, Func<JsonNode?, (HttpStatusCode, string)> Answer)> _routes = [];

    public List<(HttpMethod Method, string Path, JsonNode? Body, string? Authorization)> Requests { get; } = [];

    public static GitHubOptions Options(string? token = "secret-token") => new() { Token = token };

    public GitHubScmProvider Provider(GitHubOptions? options = null) => new(Microsoft.Extensions.Options.Options.Create(options ?? Options()), this);

    public FakeGitHub On(HttpMethod method, string path, HttpStatusCode status, string json = "{}") =>
        On(method, path, _ => (status, json));

    public FakeGitHub On(HttpMethod method, string path, Func<JsonNode?, (HttpStatusCode, string)> answer)
    {
        _routes.Add((method, path, answer));
        return this;
    }

    public IEnumerable<(HttpMethod Method, string Path, JsonNode? Body, string? Authorization)> To(HttpMethod method, string path) =>
        Requests.Where(r => r.Method == method && r.Path == path);

    public static string PullJson(int number, string state = "open", bool merged = false, string sha = "abc") => $$$"""
        {"number":{{{number}}},"html_url":"https://github.com/acme/orders-api/pull/{{{number}}}","state":"{{{state}}}",
         "merged":{{{(merged ? "true" : "false")}}},"node_id":"PR_{{{number}}}","head":{"sha":"{{{sha}}}"}}
        """;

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

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found"}""") };
    }
}
