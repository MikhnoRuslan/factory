using System.Net.Http.Headers;
using System.Net.Http.Json;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Scm.GitHub;
using Factory.Scm.Intake;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Scm.Tests;

/// <summary>
/// The whole release against a real GitHub test repository (T-010: the factory opens a pull request; auto-merge only
/// under <c>merge: auto_merge</c>). Runs only with <c>FACTORY_LIVE_GITHUB_REPO</c> set to the test repository's HTTPS
/// URL and a token in <c>Factory__Scm__GitHub__Token</c> (or <c>GITHUB_TOKEN</c>) with Contents and Pull requests
/// write access. The auto-merge test merges into the test repository's default branch, so never point it at a real one.
/// </summary>
public sealed class LiveGitHubTests : IAsyncLifetime
{
    private static readonly string? RepoUrl = Environment.GetEnvironmentVariable("FACTORY_LIVE_GITHUB_REPO");

    private static readonly string? Token = Environment.GetEnvironmentVariable("Factory__Scm__GitHub__Token")
        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-live-gh-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<(int? PullRequest, string Branch)> _cleanup = [];
    private GitHubScmProvider _github = null!;
    private WorkspaceManager _workspaces = null!;
    private ScmGateway _gateway = null!;
    private ScmRepository _repository = null!;
    private Project _project = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (RepoUrl is null || Token is null)
        {
            return;
        }

        _github = new GitHubScmProvider(Microsoft.Extensions.Options.Options.Create(new GitHubOptions { Token = Token }), new SimpleHttpClients());
        _workspaces = new WorkspaceManager(new WorkspaceOptions { Root = _root }, new ScmGitCredentials([_github]));
        _gateway = new ScmGateway([_github], _workspaces, NullLogger<ScmGateway>.Instance);
        _repository = _github.ParseRepository(RepoUrl);

        using var http = Api();
        var info = await http.GetFromJsonAsync<RepositoryInfo>($"repos/{_repository}", Ct);
        _project = new Project(1, _repository.Name, "#000000", Domain.Scm.GitHub, RepoUrl, info!.default_branch, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cleanup.Count > 0)
        {
            using var http = Api();
            foreach (var (pullRequest, branch) in _cleanup)
            {
                if (pullRequest is { } number)
                {
                    using var close = await http.PatchAsJsonAsync($"repos/{_repository}/pulls/{number}", new { state = "closed" });
                }

                using var delete = await http.DeleteAsync($"repos/{_repository}/git/refs/heads/{branch}");
            }
        }

        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Factory_opens_a_pull_request_and_updates_it_on_the_next_publish()
    {
        SkipUnlessConfigured();
        var taskId = NewTaskId();
        var workspace = await RoundAsync(taskId, "round 1");

        var first = await _gateway.PublishAsync(Request(workspace, MergePolicy.PrOnly), Ct);
        _cleanup.Add((first.PullRequest.Number, workspace.Branch));
        var second = await _gateway.PublishAsync(Request(await RoundAsync(taskId, "round 2") with { PushedCommit = first.Commit }, MergePolicy.PrOnly), Ct);

        Assert.Null(first.Merge);
        Assert.Equal(first.PullRequest.Number, second.PullRequest.Number);
        var pull = await _github.GetPullRequestAsync(_repository, second.PullRequest.Number, Ct);
        Assert.Equal((PullRequestState.Open, second.Commit), (pull.State, pull.HeadCommit));
    }

    [Fact]
    public async Task Auto_merge_merges_the_accepted_commit()
    {
        SkipUnlessConfigured();
        var workspace = await RoundAsync(NewTaskId(), "round 1");

        var result = await _gateway.PublishAsync(Request(workspace, MergePolicy.AutoMerge), Ct);
        _cleanup.Add((result.Merge?.Outcome == MergeOutcome.Merged ? null : result.PullRequest.Number, workspace.Branch));

        // A test repository without branch protection merges at once; with required checks GitHub queues it.
        Assert.NotNull(result.Merge);
        Assert.NotEqual(MergeOutcome.Blocked, result.Merge.Outcome);
        if (result.Merge.Outcome == MergeOutcome.Merged)
        {
            Assert.Equal(PullRequestState.Merged, (await _github.GetPullRequestAsync(_repository, result.PullRequest.Number, Ct)).State);
        }
    }

    /// <summary>The intake's side of GitHub Issues (T-012); needs Issues write access too. The issue is closed afterwards.</summary>
    [Fact]
    public async Task Labelled_issue_is_listed_and_gets_a_question_comment()
    {
        SkipUnlessConfigured();
        const string label = "factory-live-test";
        using var http = Api();
        using var created = await http.PostAsJsonAsync($"repos/{_repository}/issues",
            new { title = $"Dark Factory live test {NewTaskId()}", body = "Opened by `LiveGitHubTests`; closed by the test.", labels = new[] { label } }, Ct);
        created.EnsureSuccessStatusCode();
        var issue = (await created.Content.ReadFromJsonAsync<IssueInfo>(Ct))!;
        try
        {
            var listed = await _github.ListOpenIssuesAsync(_repository, label, Ct);
            var comment = await _github.AddCommentAsync(_repository, issue.number, IssueQuestions.Comment(1, [new("q1", "CSV or JSON?")]), Ct);
            var comments = await _github.ListCommentsAsync(_repository, issue.number, comment.CreatedAt.AddMinutes(-1), Ct);

            Assert.Contains(listed, i => i.Number == issue.number);
            Assert.Contains(comments, c => c.Id == comment.Id && c.Body.Contains(IssueQuestions.Marker(1), StringComparison.Ordinal));
        }
        finally
        {
            using var close = await http.PatchAsJsonAsync($"repos/{_repository}/issues/{issue.number}", new { state = "closed" }, Ct);
        }
    }

    private static void SkipUnlessConfigured() =>
        Assert.SkipWhen(RepoUrl is null || Token is null, "Set FACTORY_LIVE_GITHUB_REPO and Factory__Scm__GitHub__Token to run against GitHub.");

    /// <summary>Unique per run, so runs never share a branch on the remote.</summary>
    private static long NewTaskId() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private async Task<TaskWorkspace> RoundAsync(long taskId, string round)
    {
        var workspace = await _workspaces.EnsureAsync(new WorkspaceRequest(_project.Id, taskId, _project.RepoUrl, _project.DefaultBranch), Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, $"factory-live-{taskId}.md"), $"Live test {taskId}, {round}\n", Ct);
        await _workspaces.CommitAsync(workspace, $"factory: {round}", Ct);
        return workspace;
    }

    private PublishRequest Request(TaskWorkspace workspace, MergePolicy merge) =>
        new(_project, workspace, $"Dark Factory live test {workspace.TaskId}", "Opened by `LiveGitHubTests`; closed by the test.",
            new ReleaseSettings { Merge = merge, Reviewers = [] });

    private static HttpClient Api()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("dark-factory-tests", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

#pragma warning disable IDE1006, CA1812 // GitHub's JSON names; created by the deserializer.
    private sealed record RepositoryInfo(string default_branch);

    private sealed record IssueInfo(int number);
#pragma warning restore IDE1006, CA1812

    private sealed class SimpleHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
