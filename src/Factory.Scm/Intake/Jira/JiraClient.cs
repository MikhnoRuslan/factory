using System.Net;
using System.Text.Json.Nodes;

namespace Factory.Scm.Intake.Jira;

/// <summary>
/// The <c>Factory:Jira</c> configuration section (T-013). The token is the factory's secret, never in a profile or the
/// repository: set it as the environment variable <c>Factory__Jira__Token</c> or in user secrets.
/// </summary>
public sealed class JiraOptions
{
    public const string Section = "Factory:Jira";

    /// <summary>The site's root, e.g. <c>https://acme.atlassian.net</c>.</summary>
    public string? Site { get; set; }

    /// <summary>The e-mail of the Atlassian account the API token belongs to.</summary>
    public string? Email { get; set; }

    /// <summary>
    /// An Atlassian API token of an account that may browse the projects' issues, comment on them, edit their labels
    /// and move them through the workflow.
    /// </summary>
    public string? Token { get; set; }
}

/// <summary>An issue as the intake reads it.</summary>
/// <param name="Description">The description as plain text with light Markdown (<see cref="Adf.ToText"/>).</param>
/// <param name="StatusCategory">Jira's status category key: <c>new</c>, <c>indeterminate</c> or <c>done</c>.</param>
public sealed record JiraIssue(string Key, string Summary, string Description, IReadOnlyList<string> Labels, string? StatusCategory);

/// <param name="IsApp">Written by an app or automation account, not a person.</param>
/// <param name="Text">The body as plain text (<see cref="Adf.ToText"/>).</param>
public sealed record JiraComment(long Id, string AuthorAccountId, string AuthorName, bool IsApp, string Text, DateTimeOffset Created);

public sealed record JiraProject(string Key, string Name);

/// <summary>A Jira call that failed; <see cref="Status"/> is the HTTP status when Jira answered.</summary>
public sealed class JiraException(string message, HttpStatusCode? status = null, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// The Jira the intake reads issues from and writes comments, labels and transitions to (T-013). Jira Cloud's REST v3
/// (<see cref="JiraCloudClient"/>) so far; Jira Data Center would be another implementation (REST v2, wiki text).
/// </summary>
public interface IJiraClient
{
    /// <summary>The site, when the factory has a site and credentials for Jira; null when it has none.</summary>
    Uri? Site { get; }

    /// <summary>Issues matching <paramref name="jql"/> in its order, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<JiraIssue>> SearchAsync(string jql, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The issue read directly, not through the search index, which may lag behind a label edit by seconds; null when
    /// it is gone or hidden.
    /// </summary>
    Task<JiraIssue?> GetIssueAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The issue's newest comments (up to a thousand), oldest first.</summary>
    Task<IReadOnlyList<JiraComment>> ListCommentsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Adds a comment whose body is an ADF document (<see cref="Adf.Doc"/>).</summary>
    Task<JiraComment> AddCommentAsync(string key, JsonObject body, CancellationToken cancellationToken = default);

    /// <summary>Adds and removes labels in one edit; a label already there or already gone is fine.</summary>
    Task UpdateLabelsAsync(string key, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the issue to the status named <paramref name="status"/> by a transition available to it now. True when it
    /// moved or is there already; false when no transition leads there.
    /// </summary>
    Task<bool> TransitionToAsync(string key, string status, CancellationToken cancellationToken = default);

    /// <summary>The project with this key, or null when it does not exist or the account may not see it.</summary>
    Task<JiraProject?> GetProjectAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The account id of the credentials' account.</summary>
    Task<string> MyselfAsync(CancellationToken cancellationToken = default);
}
