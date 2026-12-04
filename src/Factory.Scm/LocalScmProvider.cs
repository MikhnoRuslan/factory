using System.Globalization;

namespace Factory.Scm;

/// <summary>
/// A bare git repository on this machine instead of an SCM (eval runs, ADR-0016, T-027). Publishing pushes the task
/// branch to it like to any origin; the pull request is only a record: <c>local:factory/42</c>, number 42, open for
/// good. Nobody reviews or merges it: the eval harness reads the branch itself.
/// </summary>
public sealed class LocalScmProvider : IScmProvider
{
    public const string UrlPrefix = "local:";

    public Domain.Scm Kind => Domain.Scm.Local;

    public ScmRepository ParseRepository(string repoUrl)
    {
        if (string.IsNullOrWhiteSpace(repoUrl) || !Path.IsPathFullyQualified(repoUrl))
        {
            throw new ScmException($"'{repoUrl}' is not a local repository path.");
        }

        return new ScmRepository("local", Path.GetFileName(Path.TrimEndingDirectorySeparator(repoUrl)));
    }

    /// <summary>The machine's own git reaches a local path; no credentials.</summary>
    public IReadOnlyDictionary<string, string>? GitConfig(string remoteUrl) => null;

    public Task<PullRequest> OpenPullRequestAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PullRequest(NumberOf(draft.Head), UrlPrefix + draft.Head, PullRequestState.Open, draft.HeadCommit));

    public Task<PullRequest> GetPullRequestAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PullRequest(number, UrlPrefix + "factory/" + number.ToString(CultureInfo.InvariantCulture), PullRequestState.Open, ""));

    public Task RequestReviewersAsync(ScmRepository repository, int number, IReadOnlyList<string> reviewers, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<MergeResult> MergeAsync(ScmRepository repository, int number, string headCommit, MergeCommit? commit, CancellationToken cancellationToken = default) =>
        Task.FromResult(new MergeResult(MergeOutcome.Blocked, "A local repository has no merges: the branch is read as it is."));

    public Task DisableAutoMergeAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>
    /// One pull request per branch, as on an SCM: the task id of a <c>factory/&lt;id&gt;</c> branch, and a number that stays
    /// the same for any other name (a manual task's own branch, T-047).
    /// </summary>
    private static int NumberOf(string branch)
    {
        if (branch.StartsWith("factory/", StringComparison.Ordinal)
            && int.TryParse(branch.AsSpan("factory/".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return id;
        }

        // FNV-1a: string.GetHashCode differs between processes, and the watcher asks again after a restart.
        var hash = 2166136261u;
        foreach (var c in branch)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return (int)(hash & int.MaxValue) is var number and > 0 ? number : 1;
    }
}
