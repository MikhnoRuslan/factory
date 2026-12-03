using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Scm.GitHub;
using Factory.Scm.Intake;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Factory.Scm;

/// <summary>
/// A task to publish: its project, its worktree, the pull request text and release rules from the profile, and the
/// message of the commit a squash or merge creates.
/// </summary>
/// <param name="AcceptedCommit">The commit acceptance passed on; a merge happens only when the pushed head is still it.</param>
public sealed record PublishRequest(
    Project Project, TaskWorkspace Workspace, string Title, string Body, ReleaseSettings Release, MergeCommit? Commit = null, string? AcceptedCommit = null);

/// <param name="Commit">The pushed head of the task branch.</param>
/// <param name="Merge">Null under <c>merge: pr_only</c>.</param>
/// <param name="ReviewersError">Why reviewers could not be requested; the pull request is open anyway.</param>
public sealed record PublishResult(string Commit, PullRequest PullRequest, MergeResult? Merge, string? ReviewersError);

/// <summary>
/// SCM Gateway (ADR-0013): one entry point for the release over the provider of the project's SCM. Publishing pushes
/// the task branch, opens (or updates) its pull request, requests the profile's reviewers and, only under
/// <c>merge: auto_merge</c>, merges it. The pipeline reaches the publish step only after a green acceptance.
/// </summary>
public sealed partial class ScmGateway(IEnumerable<IScmProvider> providers, WorkspaceManager workspaces, ILogger<ScmGateway> logger)
{
    private readonly IReadOnlyList<IScmProvider> _providers = [.. providers];

    public IScmProvider For(Domain.Scm scm) =>
        _providers.FirstOrDefault(p => p.Kind == scm) ?? throw new ScmException($"The factory has no provider for {scm}.");

    /// <summary>Pushes the task branch without a pull request: publishing is off and the task ends <c>branch_ready</c>.</summary>
    public Task<string> PushBranchAsync(TaskWorkspace workspace, CancellationToken cancellationToken = default) =>
        workspaces.PushAsync(workspace, cancellationToken);

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
    {
        var provider = For(request.Project.Scm);

        // A URL the provider cannot serve fails before anything is pushed.
        var repository = provider.ParseRepository(request.Project.RepoUrl);
        var commit = await workspaces.PushAsync(request.Workspace, cancellationToken);
        var pullRequest = await provider.OpenPullRequestAsync(
            repository,
            new PullRequestDraft(request.Workspace.Branch, commit, request.Project.DefaultBranch, request.Title, request.Body),
            cancellationToken);

        // A reviewer who left the organization must not keep an accepted change from being published.
        string? reviewersError = null;
        try
        {
            await provider.RequestReviewersAsync(repository, pullRequest.Number, request.Release.Reviewers, cancellationToken);
        }
        catch (ScmException e)
        {
            reviewersError = e.Message;
            LogReviewersFailed(e, pullRequest.Url);
        }

        // A step after acceptance (a project's own) may have committed: what was not accepted is not merged.
        var merge = request.Release.Merge != MergePolicy.AutoMerge ? null
            : pullRequest.State == PullRequestState.Merged ? new MergeResult(MergeOutcome.Merged)
            : request.AcceptedCommit is { } accepted && accepted != commit
                ? new MergeResult(MergeOutcome.Blocked, $"The branch head {commit} is not the accepted commit {accepted}: a step after acceptance changed it.")
            : await provider.MergeAsync(repository, pullRequest.Number, commit, request.Commit, cancellationToken);
        return new PublishResult(commit, pullRequest, merge, reviewersError);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not request reviewers on {PullRequest}")]
    private partial void LogReviewersFailed(Exception exception, string pullRequest);
}

/// <summary>Git credentials from the SCM providers: the first provider that serves the remote's URL gives them.</summary>
public sealed class ScmGitCredentials(IEnumerable<IScmProvider> providers) : IGitCredentials
{
    private static readonly Dictionary<string, string> None = [];

    public IReadOnlyDictionary<string, string> ConfigFor(string remoteUrl) =>
        providers.Select(p => p.GitConfig(remoteUrl)).FirstOrDefault(c => c is not null) ?? None;
}

public static class ScmServiceCollectionExtensions
{
    /// <summary>
    /// The SCM providers, their issue trackers, their git credentials for the task worktrees (<see cref="IGitCredentials"/>)
    /// and the gateway.
    /// GitHub settings come from <see cref="GitHubOptions.Section"/>. The gateway needs <see cref="WorkspaceManager"/>.
    /// </summary>
    public static IServiceCollection AddFactoryScm(this IServiceCollection services)
    {
        services.AddOptions<GitHubOptions>().BindConfiguration(GitHubOptions.Section);
        services.AddHttpClient(GitHubScmProvider.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddSingleton<GitHubScmProvider>();
        services.AddSingleton<IScmProvider>(provider => provider.GetRequiredService<GitHubScmProvider>());
        services.AddSingleton<IIssueTracker>(provider => provider.GetRequiredService<GitHubScmProvider>());
        services.AddSingleton<IScmProvider, LocalScmProvider>();
        services.AddSingleton<IGitCredentials, ScmGitCredentials>();
        services.AddSingleton<ScmGateway>();
        services.AddSingleton<Domain.Readiness.IReadinessCheck, ScmReadiness>();
        return services;
    }
}
