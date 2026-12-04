using System.Net;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;

namespace Factory.Scm.Intake.Jira;

/// <summary>
/// The Jira intake of a project (T-013): the factory has credentials for a site, they open the project of
/// <c>tasks.jira.project_key</c>, and the intake's search runs. Only for a profile that lists <c>jira</c> in
/// <c>tasks.sources</c>; any SCM, a local working copy too.
/// </summary>
public sealed class JiraReadiness(IJiraClient jira) : IReadinessCheck
{
    public const string Key = "intake.jira";

    public int Order => 11;

    public ReadinessGroup FirstGroup => ReadinessGroup.Access;

    public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Profile.Tasks.Sources.Contains(TaskSourceKind.Jira))
        {
            return [];
        }

        if (jira.Site is not { } site)
        {
            return [Item(ReadinessStatus.Failed, "jira_not_configured")];
        }

        var projectKey = context.Profile.Tasks.Jira?.ProjectKey?.Trim();
        if (!JiraReference.IsProjectKey(projectKey))
        {
            return [Item(ReadinessStatus.Failed, "jira_project_key_missing")];
        }

        var at = new Dictionary<string, string> { ["project"] = projectKey!, ["site"] = site.Host };
        try
        {
            if (await jira.GetProjectAsync(projectKey!, cancellationToken) is null)
            {
                return [Item(ReadinessStatus.Failed, "jira_project_missing", at)];
            }

            var names = IssueLabelNames.Of(context.Profile.Tasks.Labels);
            await jira.SearchAsync(JiraIssueIntake.TriggerJql(projectKey!, names), 1, cancellationToken);
            return [Item(ReadinessStatus.Ok, "jira_project_found", new Dictionary<string, string>(at) { ["label"] = names.Trigger })];
        }
        catch (JiraException e)
        {
            return [new ReadinessItem(ReadinessGroup.Access, Key, ReadinessStatus.Failed,
                e.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "jira_unauthorized" : "jira_failed", at, e.Message)];
        }
    }

    private static ReadinessItem Item(ReadinessStatus status, string code, IReadOnlyDictionary<string, string>? parameters = null) =>
        new(ReadinessGroup.Access, Key, status, code, parameters);
}
