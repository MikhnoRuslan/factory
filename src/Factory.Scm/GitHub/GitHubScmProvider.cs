using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Domain;
using Factory.Scm.Intake;
using Microsoft.Extensions.Options;

namespace Factory.Scm.GitHub;

public enum GitHubMergeMethod
{
    Merge,
    Squash,
    Rebase,
}

/// <summary>The <c>Factory:Scm:GitHub</c> configuration section. The token is the factory's secret, never in a profile.</summary>
public sealed class GitHubOptions
{
    public const string Section = "Factory:Scm:GitHub";

    /// <summary>Host of the repository URLs; a GitHub Enterprise Server host works too, with its <see cref="ApiUrl"/>.</summary>
    public string Host { get; set; } = "github.com";

    /// <summary>REST API root: <c>https://api.github.com/</c>, or <c>https://&lt;host&gt;/api/v3/</c> on GitHub Enterprise Server.</summary>
    public string ApiUrl { get; set; } = "https://api.github.com/";

    /// <summary>
    /// A fine-grained token with Contents, Pull requests (read and write) and Metadata (read) on the projects'
    /// repositories, for the API and for git over HTTPS; Issues (read and write) too when a project takes tasks from
    /// GitHub Issues. Without it git uses the machine's credentials and the API is unavailable.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>How the factory merges under <c>merge: auto_merge</c>; the repository must allow the method.</summary>
    public GitHubMergeMethod MergeMethod { get; set; } = GitHubMergeMethod.Squash;
}

/// <summary>
/// GitHub through its REST API, plus GraphQL for the one thing REST lacks: auto-merge of a pull request whose required
/// checks have not passed yet. Git gets the token as an HTTP header in environment variables, so it is never written
/// to the repository config, a URL or the worktree.
/// </summary>
public sealed partial class GitHubScmProvider(IOptions<GitHubOptions> options, IHttpClientFactory httpClients) : IScmProvider, IIssueTracker
{
    public const string HttpClientName = "github";

    /// <summary>GitHub's largest page; a listing stops after <see cref="MaxPages"/> of them.</summary>
    private const int PageSize = 100;

    private const int MaxPages = 10;

    private readonly GitHubOptions _options = options.Value;

    public Domain.Scm Kind => Domain.Scm.GitHub;

    private Uri ApiRoot => new(_options.ApiUrl.TrimEnd('/') + "/");

    /// <summary><c>https://api.github.com/graphql</c>, or <c>https://&lt;host&gt;/api/graphql</c> next to <c>/api/v3</c>.</summary>
    private Uri GraphQlUri
    {
        get
        {
            var api = _options.ApiUrl.TrimEnd('/');
            return api.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase)
                ? new Uri(api[..^"/v3".Length] + "/graphql")
                : new Uri(api + "/graphql");
        }
    }

    public ScmRepository ParseRepository(string repoUrl)
    {
        // A password in the URL would end up in the repository config, where agents can read it: tokens belong in
        // the factory's configuration.
        if (Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out var uri) && uri.UserInfo.Contains(':', StringComparison.Ordinal))
        {
            throw new ScmException($"The repository URL '{Redact(repoUrl)}' contains a password; set the token in {GitHubOptions.Section}:Token instead.");
        }

        var match = RepositoryUrlPattern().Match(repoUrl.Trim());
        if (!match.Success
            || !string.Equals(match.Groups["host"].Value, _options.Host, StringComparison.OrdinalIgnoreCase)
            || match.Groups["name"].Value is "." or "..")
        {
            throw new ScmException($"'{Redact(repoUrl)}' is not a repository URL on {_options.Host}.");
        }

        return new ScmRepository(match.Groups["owner"].Value, match.Groups["name"].Value);
    }

    public IReadOnlyDictionary<string, string>? GitConfig(string remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(_options.Token)
            || !Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, _options.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Scoped to the host (and its port, which git matches too), so a submodule or redirect elsewhere never gets
        // the token.
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + _options.Token));
        var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
        return new Dictionary<string, string> { [$"http.https://{host}/.extraheader"] = "AUTHORIZATION: basic " + basic };
    }

    public async Task<PullRequest> OpenPullRequestAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(repository, draft, cancellationToken) is { } existing)
        {
            return await ReuseAsync(repository, existing, draft, cancellationToken);
        }

        var create = new JsonObject
        {
            ["title"] = draft.Title,
            ["body"] = draft.Body,
            ["head"] = draft.Head,
            ["base"] = draft.Base,
            ["maintainer_can_modify"] = false,
        };
        var created = await TrySendAsync(HttpMethod.Post, $"{Repo(repository)}/pulls", create, cancellationToken);
        if (created.Status == HttpStatusCode.Created)
        {
            return ReadPullRequest(created.Body);
        }

        // Another publisher of the same task opened it, or merged it, in between.
        if (created.Status == HttpStatusCode.UnprocessableEntity && await FindAsync(repository, draft, cancellationToken) is { } raced)
        {
            return await ReuseAsync(repository, raced, draft, cancellationToken);
        }

        throw Failure("open a pull request", created);
    }

    /// <summary>An open pull request gets the new title and description; a merged one is returned as it is.</summary>
    private async Task<PullRequest> ReuseAsync(ScmRepository repository, PullRequest existing, PullRequestDraft draft, CancellationToken cancellationToken) =>
        existing.State == PullRequestState.Merged
            ? existing
            : ReadPullRequest(await SendAsync(HttpMethod.Patch, $"{Repo(repository)}/pulls/{existing.Number}",
                new JsonObject { ["title"] = draft.Title, ["body"] = draft.Body }, cancellationToken));

    /// <summary>
    /// The pull request of this branch into this base: the open one, or else one already merged with the same head
    /// commit (a publish that merged and died before it was recorded).
    /// </summary>
    private async Task<PullRequest?> FindAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken)
    {
        var head = Uri.EscapeDataString($"{repository.Owner}:{draft.Head}");
        var list = await SendAsync(HttpMethod.Get,
            $"{Repo(repository)}/pulls?state=all&head={head}&base={Uri.EscapeDataString(draft.Base)}&per_page=30", null, cancellationToken);
        var pulls = list is JsonArray items ? items.Select(ReadPullRequest).ToList() : [];
        return pulls.FirstOrDefault(p => p.State == PullRequestState.Open)
            ?? pulls.FirstOrDefault(p => p.State == PullRequestState.Merged && p.HeadCommit == draft.HeadCommit);
    }

    public async Task<PullRequest> GetPullRequestAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
        ReadPullRequest(await SendAsync(HttpMethod.Get, $"{Repo(repository)}/pulls/{number}", null, cancellationToken));

    public async Task RequestReviewersAsync(ScmRepository repository, int number, IReadOnlyList<string> reviewers, CancellationToken cancellationToken = default)
    {
        if (reviewers.Count == 0)
        {
            return;
        }

        var users = new JsonArray();
        var teams = new JsonArray();
        foreach (var reviewer in reviewers.Select(r => r.Trim().TrimStart('@')))
        {
            var slash = reviewer.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0)
            {
                users.Add(reviewer);
            }
            else if (string.Equals(reviewer[..slash], repository.Owner, StringComparison.OrdinalIgnoreCase))
            {
                teams.Add(reviewer[(slash + 1)..]);
            }
            else
            {
                throw new ScmException($"Reviewer team '{reviewer}' is not a team of {repository.Owner}.");
            }
        }

        await SendAsync(HttpMethod.Post, $"{Repo(repository)}/pulls/{number}/requested_reviewers",
            new JsonObject { ["reviewers"] = users, ["team_reviewers"] = teams }, cancellationToken);
    }

    /// <summary>The token's permissions on the repository: pushing a branch and opening a pull request both take <c>push</c>.</summary>
    public async Task<ScmAccess?> AccessAsync(ScmRepository repository, CancellationToken cancellationToken = default)
    {
        var repo = await SendAsync(HttpMethod.Get, Repo(repository), null, cancellationToken);
        var push = repo?["permissions"]?["push"]?.GetValue<bool>() ?? false;
        return new ScmAccess(push, push);
    }

    public async Task<bool?> HasLabelAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default)
    {
        var response = await TrySendAsync(HttpMethod.Get, $"{Repo(repository)}/labels/{Uri.EscapeDataString(label)}", null, cancellationToken);
        return response.Status switch
        {
            HttpStatusCode.OK => true,
            HttpStatusCode.NotFound => false,
            _ => throw Failure($"GET {Repo(repository)}/labels", response),
        };
    }

    public async Task<IReadOnlyList<ReviewComment>> ListReviewCommentsAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default)
    {
        var comments = new List<ReviewComment>();
        static string? Human(JsonNode? item) =>
            item?["user"] is JsonObject user && user["type"]?.GetValue<string>() != "Bot" ? user["login"]?.GetValue<string>() : null;

        // The first page of each is plenty: memory wants the points people made, not every reply.
        if (await SendAsync(HttpMethod.Get, $"{Repo(repository)}/pulls/{number}/reviews?per_page=100", null, cancellationToken) is JsonArray reviews)
        {
            foreach (var review in reviews)
            {
                if (Human(review) is { } author && review!["body"]?.GetValue<string>() is { Length: > 0 } body)
                {
                    comments.Add(new ReviewComment(author, body, review["html_url"]?.GetValue<string>() ?? ""));
                }
            }
        }

        if (await SendAsync(HttpMethod.Get, $"{Repo(repository)}/pulls/{number}/comments?per_page=100", null, cancellationToken) is JsonArray lines)
        {
            foreach (var line in lines)
            {
                if (Human(line) is { } author && line!["body"]?.GetValue<string>() is { Length: > 0 } body)
                {
                    var number2 = line["line"] is JsonValue l && l.TryGetValue<int>(out var at) ? at
                        : line["original_line"] is JsonValue o && o.TryGetValue<int>(out var was) ? was : (int?)null;
                    comments.Add(new ReviewComment(author, body, line["html_url"]?.GetValue<string>() ?? "", line["path"]?.GetValue<string>(), number2));
                }
            }
        }

        return comments;
    }

    public async Task<MergeResult> MergeAsync(ScmRepository repository, int number, string headCommit, MergeCommit? commit, CancellationToken cancellationToken = default)
    {
        var pull = await SendAsync(HttpMethod.Get, $"{Repo(repository)}/pulls/{number}", null, cancellationToken);
        switch (ReadPullRequest(pull).State)
        {
            case PullRequestState.Merged:
                return new MergeResult(MergeOutcome.Merged);
            case PullRequestState.Closed:
                return new MergeResult(MergeOutcome.Blocked, "The pull request is closed.");
        }

        // An earlier attempt of the step already queued it (and died before recording that).
        if (pull?["auto_merge"] is JsonObject)
        {
            return new MergeResult(MergeOutcome.Queued, "GitHub's auto-merge is already on.");
        }

        var method = _options.MergeMethod.ToString().ToLowerInvariant();
        var request = new JsonObject { ["merge_method"] = method, ["sha"] = headCommit };
        if (commit is not null && _options.MergeMethod != GitHubMergeMethod.Rebase)
        {
            request["commit_title"] = commit.Title;
            request["commit_message"] = commit.Message;
        }

        var merge = await TrySendAsync(HttpMethod.Put, $"{Repo(repository)}/pulls/{number}/merge", request, cancellationToken);
        switch (merge.Status)
        {
            case HttpStatusCode.OK:
                return new MergeResult(MergeOutcome.Merged);
            case HttpStatusCode.Conflict:
                return new MergeResult(MergeOutcome.Blocked, $"The pull request head is no longer {headCommit}: {ErrorText(merge.Body)}");
            case HttpStatusCode.MethodNotAllowed:
                // Not mergeable now: required checks or reviews pending, a conflict, or the method is not allowed.
                var reason = ErrorText(merge.Body);
                var nodeId = pull?["node_id"]?.GetValue<string>() ?? throw new ScmException("GitHub returned a pull request without node_id.");
                var autoMergeError = await EnableAutoMergeAsync(nodeId, headCommit, commit, cancellationToken);
                return autoMergeError is null
                    ? new MergeResult(MergeOutcome.Queued, reason)
                    : new MergeResult(MergeOutcome.Blocked, $"{reason}; auto-merge: {autoMergeError}");
            default:
                throw Failure("merge the pull request", merge);
        }
    }

    /// <summary>Turns on GitHub's auto-merge; returns GitHub's error when it refuses (auto-merge off in the repository, a conflict).</summary>
    private async Task<string?> EnableAutoMergeAsync(string nodeId, string headCommit, MergeCommit? commit, CancellationToken cancellationToken)
    {
        const string mutation = """
            mutation($id: ID!, $method: PullRequestMergeMethod!, $head: GitObjectID!, $headline: String, $body: String) {
              enablePullRequestAutoMerge(input: {pullRequestId: $id, mergeMethod: $method, expectedHeadOid: $head, commitHeadline: $headline, commitBody: $body}) {
                pullRequest { number }
              }
            }
            """;
        var withMessage = commit is not null && _options.MergeMethod != GitHubMergeMethod.Rebase;
        var request = new JsonObject
        {
            ["query"] = mutation,
            ["variables"] = new JsonObject
            {
                ["id"] = nodeId,
                ["method"] = _options.MergeMethod.ToString().ToUpperInvariant(),
                ["head"] = headCommit,
                ["headline"] = withMessage ? commit!.Title : null,
                ["body"] = withMessage ? commit!.Message : null,
            },
        };
        var response = await TrySendAsync(HttpMethod.Post, GraphQlUri, request, cancellationToken);
        if (response.Status != HttpStatusCode.OK)
        {
            return ErrorText(response.Body);
        }

        if (response.Body?["errors"] is JsonArray { Count: > 0 } errors)
        {
            return string.Join("; ", errors.Select(e => e?["message"]?.GetValue<string>()).Where(m => m is not null));
        }

        // Anything else than the mutation's own payload (a proxy's page, an empty answer) did not turn it on.
        return response.Body?["data"]?["enablePullRequestAutoMerge"] is JsonObject ? null : "GitHub did not confirm auto-merge.";
    }

    public async Task DisableAutoMergeAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default)
    {
        var pull = await SendAsync(HttpMethod.Get, $"{Repo(repository)}/pulls/{number}", null, cancellationToken);
        var nodeId = pull?["node_id"]?.GetValue<string>() ?? throw new ScmException("GitHub returned a pull request without node_id.");
        const string mutation = """
            mutation($id: ID!) {
              disablePullRequestAutoMerge(input: {pullRequestId: $id}) {
                pullRequest { number }
              }
            }
            """;
        var response = await TrySendAsync(HttpMethod.Post, GraphQlUri,
            new JsonObject { ["query"] = mutation, ["variables"] = new JsonObject { ["id"] = nodeId } }, cancellationToken);
        if (response.Status != HttpStatusCode.OK || response.Body?["errors"] is JsonArray { Count: > 0 })
        {
            throw new ScmException($"GitHub could not turn off auto-merge of #{number}: {ErrorText(response.Body)}", response.Status);
        }
    }

    public async Task<IReadOnlyList<Issue>> ListOpenIssuesAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default)
    {
        var query = $"state=open&labels={Uri.EscapeDataString(label)}&sort=created&direction=asc";
        var items = await ListAsync($"{Repo(repository)}/issues", query, cancellationToken);

        // The issues API lists pull requests too; they carry a pull_request object.
        return [.. items.OfType<JsonObject>().Where(i => i["pull_request"] is null).Select(ReadIssue)];
    }

    public async Task UpdateLabelsAsync(
        ScmRepository repository, int number, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default)
    {
        var path = $"{Repo(repository)}/issues/{number.ToString(CultureInfo.InvariantCulture)}/labels";
        foreach (var label in remove.Except(add, StringComparer.Ordinal).Distinct(StringComparer.Ordinal))
        {
            // GitHub answers 404 for a label that is not on the issue: already gone is fine.
            var response = await TrySendAsync(HttpMethod.Delete, $"{path}/{Uri.EscapeDataString(label)}", null, cancellationToken);
            if (response.Status is not (HttpStatusCode.OK or HttpStatusCode.NoContent or HttpStatusCode.NotFound))
            {
                throw Failure($"take label {label} off #{number.ToString(CultureInfo.InvariantCulture)}", response);
            }
        }

        if (add.Count == 0)
        {
            return;
        }

        // The answer lists the issue's labels: one the repository lacked may be missing from it, so it is created and
        // added again. Still missing is an error, so the intake does not record a label the issue does not carry.
        var missing = await AddLabelsAsync(path, add, cancellationToken);
        if (missing.Count > 0)
        {
            foreach (var label in missing)
            {
                var created = await TrySendAsync(HttpMethod.Post, $"{Repo(repository)}/labels", new JsonObject { ["name"] = label }, cancellationToken);
                if (created.Status is not (HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity)) // 422: someone created it meanwhile
                {
                    throw Failure($"create label {label}", created);
                }
            }

            missing = await AddLabelsAsync(path, missing, cancellationToken);
            if (missing.Count > 0)
            {
                throw new ScmException($"GitHub did not put {string.Join(", ", missing)} on #{number.ToString(CultureInfo.InvariantCulture)}.");
            }
        }
    }

    /// <summary>Adds the labels to an issue; returns those its answer does not list.</summary>
    private async Task<List<string>> AddLabelsAsync(string path, IReadOnlyCollection<string> add, CancellationToken cancellationToken)
    {
        var labels = await SendAsync(HttpMethod.Post, path, new JsonObject { ["labels"] = new JsonArray([.. add.Select(l => (JsonNode)l)]) }, cancellationToken);
        var on = (labels as JsonArray ?? []).Select(l => l?["name"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. add.Where(l => !on.Contains(l))];
    }

    /// <summary>All pages of a listing, up to <see cref="MaxPages"/>: a page shorter than <see cref="PageSize"/> is the last.</summary>
    private async Task<List<JsonNode?>> ListAsync(string path, string query, CancellationToken cancellationToken)
    {
        var items = new List<JsonNode?>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = query.Length == 0 ? "" : "&";
            var list = await SendAsync(HttpMethod.Get,
                $"{path}?{query}{separator}per_page={PageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}",
                null, cancellationToken);
            if (list is not JsonArray entries)
            {
                throw new ScmException($"GitHub returned no list for {path}.");
            }

            items.AddRange(entries);
            if (entries.Count < PageSize)
            {
                break;
            }
        }

        return items;
    }

    private static Issue ReadIssue(JsonObject issue) => new(
        issue["number"]!.GetValue<int>(),
        issue["title"]?.GetValue<string>() ?? "",
        issue["body"]?.GetValue<string>() ?? "",
        issue["user"]?["login"]?.GetValue<string>() ?? "",
        issue["html_url"]?.GetValue<string>() ?? "");

    private static PullRequest ReadPullRequest(JsonNode? pull)
    {
        if (pull is null)
        {
            throw new ScmException("GitHub returned an empty pull request.");
        }

        var state = pull["merged"]?.GetValue<bool>() == true || pull["merged_at"]?.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? PullRequestState.Merged
            : pull["state"]?.GetValue<string>() == "open" ? PullRequestState.Open : PullRequestState.Closed;
        return new PullRequest(
            pull["number"]!.GetValue<int>(),
            pull["html_url"]!.GetValue<string>(),
            state,
            pull["head"]!["sha"]!.GetValue<string>());
    }

    private static string Repo(ScmRepository repository) =>
        $"repos/{Uri.EscapeDataString(repository.Owner)}/{Uri.EscapeDataString(repository.Name)}";

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var response = await TrySendAsync(method, new Uri(ApiRoot, path), body, cancellationToken);
        return (int)response.Status is >= 200 and < 300
            ? response.Body
            : throw Failure($"{method} {path}", response);
    }

    private Task<Response> TrySendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken) =>
        TrySendAsync(method, new Uri(ApiRoot, path), body, cancellationToken);

    private async Task<Response> TrySendAsync(HttpMethod method, Uri uri, JsonObject? body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Token))
        {
            throw new ScmException($"No GitHub token: set {GitHubOptions.Section}:Token (environment variable Factory__Scm__GitHub__Token).");
        }

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("dark-factory", "1.0"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var client = httpClients.CreateClient(HttpClientName);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? json = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    json = JsonNode.Parse(text);
                }
                catch (System.Text.Json.JsonException)
                {
                    json = new JsonObject { ["message"] = text.Length > 300 ? text[..300] : text };
                }
            }

            return new Response(response.StatusCode, json);
        }
        catch (HttpRequestException e)
        {
            throw new ScmException($"GitHub is unreachable at {uri.GetLeftPart(UriPartial.Authority)}: {e.Message}", null, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout: GitHub did not answer, which is an SCM failure, not a shutdown.
            throw new ScmException($"GitHub at {uri.GetLeftPart(UriPartial.Authority)} did not answer in time.", null, e);
        }
    }

    private static ScmException Failure(string action, Response response) =>
        new($"GitHub could not {action}: {(int)response.Status} {ErrorText(response.Body)}", response.Status);

    /// <summary>GitHub's error message plus the details it lists under <c>errors</c>.</summary>
    private static string ErrorText(JsonNode? body)
    {
        if (body is not JsonObject error)
        {
            return "no details";
        }

        var parts = new List<string>();
        if (error["message"]?.GetValue<string>() is { } message)
        {
            parts.Add(message);
        }

        if (error["errors"] is JsonArray details)
        {
            // An entry has either its own message or a field and a code (missing, invalid, already_exists...).
            parts.AddRange(details.Select(d => d is JsonObject o
                    ? o["message"]?.ToString() ?? $"{o["field"]}: {o["code"]}"
                    : d?.ToString())
                .OfType<string>());
        }

        return parts.Count == 0 ? "no details" : string.Join("; ", parts);
    }

    private sealed record Response(HttpStatusCode Status, JsonNode? Body);

    /// <summary>The URL without its user part, for messages.</summary>
    private static string Redact(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? url.Replace(uri.UserInfo + "@", "***@", StringComparison.Ordinal)
            : url;

    /// <summary>
    /// <c>https://host/owner/name(.git)</c>, <c>ssh://git@host/owner/name.git</c> or <c>git@host:owner/name.git</c>.
    /// </summary>
    [GeneratedRegex(@"^(?:(?:https|ssh)://(?:[^@/]+@)?(?<host>[^/:@]+)(?::\d+)?/|[^@/:]+@(?<host>[^/:@]+):)(?<owner>[A-Za-z0-9][A-Za-z0-9-]*)/(?<name>[A-Za-z0-9._-]+?)(?:\.git)?/?$")]
    private static partial Regex RepositoryUrlPattern();
}
