using System.Net;
using Factory.Domain;

namespace Factory.Scm;

/// <summary>A repository on an SCM: <c>owner/name</c> on GitHub, <c>workspace/slug</c> on Bitbucket.</summary>
public sealed record ScmRepository(string Owner, string Name)
{
    public override string ToString() => $"{Owner}/{Name}";
}

/// <summary>What a pull request is opened with: the task branch, at the commit just pushed, into the default branch.</summary>
public sealed record PullRequestDraft(string Head, string HeadCommit, string Base, string Title, string Body);

public enum PullRequestState
{
    Open,
    Closed,
    Merged,
}

public sealed record PullRequest(int Number, string Url, PullRequestState State, string HeadCommit);

public enum MergeOutcome
{
    /// <summary>The pull request is merged.</summary>
    Merged,

    /// <summary>
    /// The repository does not allow merging yet (its required checks or reviews are pending); the SCM merges it on
    /// its own once they pass.
    /// </summary>
    Queued,

    /// <summary>Not merged and not queued: the reason is in <see cref="MergeResult.Detail"/>.</summary>
    Blocked,
}

public sealed record MergeResult(MergeOutcome Outcome, string? Detail = null);

/// <summary>The commit a squash or merge creates: its first line and its body.</summary>
public sealed record MergeCommit(string Title, string Message);

/// <summary>A human's review comment on a pull request: a review's text, or a comment on a line of a file.</summary>
public sealed record ReviewComment(string Author, string Body, string Url, string? Path = null, int? Line = null);

/// <summary>An SCM call that failed; the message carries the provider's own explanation.</summary>
public sealed class ScmException(string message, HttpStatusCode? status = null, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// One SCM (ADR-0013). Git itself (clone, fetch, push) goes through the task's worktree with the provider's
/// credentials from <see cref="GitConfig"/>; pull requests, reviewers and merges go through the provider's API.
/// </summary>
public interface IScmProvider
{
    Domain.Scm Kind { get; }

    /// <summary>The repository behind a project's URL; throws <see cref="ScmException"/> for a URL this provider does not serve.</summary>
    ScmRepository ParseRepository(string repoUrl);

    /// <summary>
    /// Git configuration that gives git the factory's credentials for <paramref name="remoteUrl"/>; null when the URL
    /// is not this provider's or the factory has no token for it.
    /// </summary>
    IReadOnlyDictionary<string, string>? GitConfig(string remoteUrl);

    /// <summary>
    /// Opens a pull request from the draft's head branch into its base, or updates the title and description of the
    /// one already open: publishing a task again (a retry, a new round) never opens a second pull request. A pull
    /// request already merged at the draft's head commit is returned as it is.
    /// </summary>
    Task<PullRequest> OpenPullRequestAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken = default);

    Task<PullRequest> GetPullRequestAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default);

    /// <summary>Requests reviews: user names, or <c>owner/team</c> for a team of the repository's owner.</summary>
    Task RequestReviewersAsync(ScmRepository repository, int number, IReadOnlyList<string> reviewers, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges the pull request if its head is still <paramref name="headCommit"/>, the commit the factory accepted. When
    /// the repository's own rules do not allow it yet, asks the SCM to merge it once they pass.
    /// </summary>
    Task<MergeResult> MergeAsync(ScmRepository repository, int number, string headCommit, MergeCommit? commit, CancellationToken cancellationToken = default);

    /// <summary>Turns off the SCM's own auto-merge of a pull request (its head moved away from the accepted commit).</summary>
    Task DisableAutoMergeAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default);

    /// <summary>
    /// The review comments people (not bots) left on a pull request, for project memory (ADR-0018); none where the
    /// provider cannot list them.
    /// </summary>
    Task<IReadOnlyList<ReviewComment>> ListReviewCommentsAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReviewComment>>([]);

    /// <summary>What the factory's token may do in the repository (T-035); null where the provider cannot tell.</summary>
    Task<ScmAccess?> AccessAsync(ScmRepository repository, CancellationToken cancellationToken = default) =>
        Task.FromResult<ScmAccess?>(null);

    /// <summary>Whether the repository has an issue label (the intake's trigger, T-035); null where the provider cannot tell.</summary>
    Task<bool?> HasLabelAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);
}
