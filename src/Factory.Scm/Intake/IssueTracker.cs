namespace Factory.Scm.Intake;

/// <summary>An open issue of a repository, as the intake reads it.</summary>
/// <param name="Author">Login of the person who opened it.</param>
public sealed record Issue(int Number, string Title, string Body, string Author, string Url);

/// <summary>
/// The issues of an SCM that the factory takes tasks from and labels (ADR-0012). GitHub only so far; a tracker is
/// chosen by the project's <see cref="Kind"/>. The factory writes nothing into an issue but its labels.
/// </summary>
public interface IIssueTracker
{
    Domain.Scm Kind { get; }

    /// <summary>The repository behind a project's URL; throws <see cref="ScmException"/> for a URL this tracker does not serve.</summary>
    ScmRepository ParseRepository(string repoUrl);

    /// <summary>Open issues (not pull requests) that carry <paramref name="label"/>, oldest first.</summary>
    Task<IReadOnlyList<Issue>> ListOpenIssuesAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default);

    /// <summary>Adds and removes labels of an issue; a label already there or already gone is fine.</summary>
    Task UpdateLabelsAsync(
        ScmRepository repository, int number, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default);
}
