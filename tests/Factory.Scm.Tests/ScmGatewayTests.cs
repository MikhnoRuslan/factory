using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Scm.Tests;

/// <summary>
/// Publishing a task: the branch reaches a real (local) remote, the pull request goes to the provider, and the merge
/// happens only under <c>merge: auto_merge</c>.
/// </summary>
public sealed class ScmGatewayTests : IAsyncLifetime
{
    private readonly RecordingProvider _provider = new();
    private readonly GitRunner _git = new();
    private string _root = null!;
    private string _origin = null!;
    private WorkspaceManager _workspaces = null!;
    private ScmGateway _gateway = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "factory-scm-" + Guid.NewGuid().ToString("N")[..8]);
        _origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(_root);
        await _git.RunAsync(_root, ["init", "--bare", "--quiet", "--initial-branch=main", _origin], Ct);
        await _git.RunAsync(_root, ["init", "--quiet", "--initial-branch=main", seed], Ct);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "# orders-api\n", Ct);
        await _git.RunAsync(seed, ["add", "--all"], Ct);
        await _git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init"], Ct);
        await _git.RunAsync(seed, ["push", "--quiet", _origin, "main"], Ct);

        _workspaces = new WorkspaceManager(new WorkspaceOptions { Root = Path.Combine(_root, "factory") });
        _gateway = new ScmGateway([_provider], _workspaces, NullLogger<ScmGateway>.Instance);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Pr_only_pushes_the_branch_opens_the_pull_request_and_does_not_merge()
    {
        var (project, workspace, commit) = await TaskWithRoundAsync(7);

        var result = await _gateway.PublishAsync(Request(project, workspace, MergePolicy.PrOnly, ["alice"]), Ct);

        Assert.Equal(commit, result.Commit);
        Assert.Equal(commit, await _git.RunAsync(_origin, ["rev-parse", "refs/heads/factory/7"], Ct));
        Assert.Equal(new PullRequestDraft("factory/7", commit, "main", "Add order export", "Report"), _provider.Drafts.Single());
        Assert.Equal(["alice"], _provider.Reviewers.Single());
        Assert.Null(result.Merge);
        Assert.Empty(_provider.Merges);
    }

    [Fact]
    public async Task Auto_merge_merges_the_pushed_commit()
    {
        var (project, workspace, commit) = await TaskWithRoundAsync(8);

        var result = await _gateway.PublishAsync(Request(project, workspace, MergePolicy.AutoMerge, []), Ct);

        Assert.Equal(MergeOutcome.Merged, result.Merge?.Outcome);
        Assert.Equal((new ScmRepository("acme", "orders-api"), 1, commit), _provider.Merges.Single());
    }

    [Fact]
    public async Task Reviewer_that_cannot_be_requested_does_not_stop_the_release()
    {
        var (project, workspace, _) = await TaskWithRoundAsync(9);
        _provider.ReviewersFail = true;

        var result = await _gateway.PublishAsync(Request(project, workspace, MergePolicy.AutoMerge, ["gone"]), Ct);

        Assert.Contains("not a collaborator", result.ReviewersError, StringComparison.Ordinal);
        Assert.Equal(MergeOutcome.Merged, result.Merge?.Outcome);
    }

    [Fact]
    public async Task Url_the_provider_does_not_serve_fails_before_anything_is_pushed()
    {
        var (project, workspace, _) = await TaskWithRoundAsync(10);
        _provider.Rejects = true;

        await Assert.ThrowsAsync<ScmException>(() => _gateway.PublishAsync(Request(project, workspace, MergePolicy.PrOnly, []), Ct));

        var remote = await _git.TryRunAsync(_origin, ["rev-parse", "--verify", "--quiet", "refs/heads/factory/10"], Ct);
        Assert.NotEqual(0, remote.ExitCode);
    }

    [Fact]
    public async Task Bitbucket_project_has_no_provider_yet()
    {
        var (project, workspace, _) = await TaskWithRoundAsync(11);

        await Assert.ThrowsAsync<ScmException>(() =>
            _gateway.PublishAsync(Request(project with { Scm = Domain.Scm.Bitbucket }, workspace, MergePolicy.PrOnly, []), Ct));
    }

    [Fact]
    public async Task Branch_can_be_pushed_without_a_pull_request()
    {
        var (_, workspace, commit) = await TaskWithRoundAsync(12);

        Assert.Equal(commit, await _gateway.PushBranchAsync(workspace, Ct));
        Assert.Equal(commit, await _git.RunAsync(_origin, ["rev-parse", "refs/heads/factory/12"], Ct));
        Assert.Empty(_provider.Drafts);
    }

    private async Task<(Project, TaskWorkspace, string)> TaskWithRoundAsync(long taskId)
    {
        var project = new Project(1, "orders-api", "#000000", Domain.Scm.GitHub, _origin, "main", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var workspace = await _workspaces.EnsureAsync(new WorkspaceRequest(project.Id, taskId, _origin, "main"), Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Export.cs"), "class Export {}", Ct);
        var commit = await _workspaces.CommitAsync(workspace, "factory: round 1", Ct);
        return (project, workspace, commit);
    }

    private static PublishRequest Request(Project project, TaskWorkspace workspace, MergePolicy merge, IReadOnlyList<string> reviewers) =>
        new(project, workspace, "Add order export", "Report", new ReleaseSettings { Merge = merge, Reviewers = reviewers });

    /// <summary>Serves any URL as acme/orders-api (the remote in these tests is a local folder) and records the calls.</summary>
    private sealed class RecordingProvider : IScmProvider
    {
        public List<PullRequestDraft> Drafts { get; } = [];

        public List<IReadOnlyList<string>> Reviewers { get; } = [];

        public List<(ScmRepository, int, string)> Merges { get; } = [];

        public bool ReviewersFail { get; set; }

        public bool Rejects { get; set; }

        public Domain.Scm Kind => Domain.Scm.GitHub;

        public ScmRepository ParseRepository(string repoUrl) =>
            Rejects ? throw new ScmException("not served") : new ScmRepository("acme", "orders-api");

        public IReadOnlyDictionary<string, string>? GitConfig(string remoteUrl) => null;

        public Task<PullRequest> OpenPullRequestAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            return Task.FromResult(new PullRequest(1, "https://github.com/acme/orders-api/pull/1", PullRequestState.Open, "head"));
        }

        public Task<PullRequest> GetPullRequestAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RequestReviewersAsync(ScmRepository repository, int number, IReadOnlyList<string> reviewers, CancellationToken cancellationToken = default)
        {
            Reviewers.Add(reviewers);
            return ReviewersFail ? Task.FromException(new ScmException("Reviews may only be requested from collaborators: gone is not a collaborator")) : Task.CompletedTask;
        }

        public Task DisableAutoMergeAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MergeResult> MergeAsync(ScmRepository repository, int number, string headCommit, MergeCommit? commit, CancellationToken cancellationToken = default)
        {
            Merges.Add((repository, number, headCommit));
            return Task.FromResult(new MergeResult(MergeOutcome.Merged));
        }
    }
}
