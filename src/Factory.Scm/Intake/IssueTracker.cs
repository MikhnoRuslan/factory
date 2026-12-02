namespace Factory.Scm.Intake;

/// <summary>An open issue of a repository, as the intake reads it.</summary>
/// <param name="Author">Login of the person who opened it.</param>
public sealed record Issue(int Number, string Title, string Body, string Author, string Url);

/// <summary>
/// What GitHub says about a commenter's relation to the repository: <c>OWNER</c>, <c>MEMBER</c>, <c>COLLABORATOR</c>,
/// <c>CONTRIBUTOR</c>, <c>FIRST_TIME_CONTRIBUTOR</c>, <c>FIRST_TIMER</c>, <c>MANNEQUIN</c> or <c>NONE</c>.
/// </summary>
/// <param name="IsBot">The comment comes from a bot or app account.</param>
public sealed record IssueComment(long Id, string Author, string AuthorAssociation, bool IsBot, string Body, DateTimeOffset CreatedAt, string Url);

/// <summary>
/// The issues of an SCM that the factory takes tasks from and asks questions in (ADR-0012). GitHub only so far; a
/// tracker is chosen by the project's <see cref="Kind"/>.
/// </summary>
public interface IIssueTracker
{
    Domain.Scm Kind { get; }

    /// <summary>The repository behind a project's URL; throws <see cref="ScmException"/> for a URL this tracker does not serve.</summary>
    ScmRepository ParseRepository(string repoUrl);

    /// <summary>Open issues (not pull requests) that carry <paramref name="label"/>, oldest first.</summary>
    Task<IReadOnlyList<Issue>> ListOpenIssuesAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default);

    /// <summary>Comments of an issue in the order they were written; <paramref name="since"/> skips those not updated since.</summary>
    Task<IReadOnlyList<IssueComment>> ListCommentsAsync(ScmRepository repository, int number, DateTimeOffset? since, CancellationToken cancellationToken = default);

    Task<IssueComment> AddCommentAsync(ScmRepository repository, int number, string body, CancellationToken cancellationToken = default);
}
