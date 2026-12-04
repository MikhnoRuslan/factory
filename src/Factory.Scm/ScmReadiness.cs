using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Workspace;

namespace Factory.Scm;

/// <summary>What the factory may do in a repository: push a branch, open a pull request.</summary>
public sealed record ScmAccess(bool CanPush, bool CanOpenPullRequests);

/// <summary>
/// What the SCM gateway needs for a project (T-035): the repository can be read (the check's checkout already fetched
/// it), the factory's token may push and open pull requests, and the intake label of GitHub Issues exists.
/// </summary>
public sealed class ScmReadiness(ScmGateway gateway, WorkspaceManager workspaces) : IReadinessCheck
{
    public int Order => 10;

    public ReadinessGroup FirstGroup => ReadinessGroup.Access;

    /// <summary>
    /// A local working copy (T-039): a task ends with its <c>factory/&lt;task&gt;</c> branch pushed into it, the checked-out
    /// branch and the files there untouched. Publish PR has nothing to open there: on, it only records a pull request
    /// nobody can see, so it warns.
    /// </summary>
    public static ReadinessItem LocalItem(Project project, FactoryProfile profile) => profile.Steps.Publish.Enabled
        ? new ReadinessItem(ReadinessGroup.Access, "scm.local", ReadinessStatus.Warning, "local_publish_on",
            new Dictionary<string, string> { ["path"] = project.RepoUrl })
        : new ReadinessItem(ReadinessGroup.Access, "scm.local", ReadinessStatus.Ok, "local_branches",
            new Dictionary<string, string> { ["path"] = project.RepoUrl });

    public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default)
    {
        var project = context.Project;

        // The checkout was fetched with the factory's credentials: clone and fetch work.
        var items = new List<ReadinessItem>
        {
            new(ReadinessGroup.Access, "scm.fetch", ReadinessStatus.Ok, "fetched",
                new Dictionary<string, string> { ["branch"] = project.DefaultBranch, ["commit"] = context.Commit[..Math.Min(12, context.Commit.Length)] }),
        };

        if (project.Scm == Domain.Scm.Local)
        {
            items.Add(LocalItem(project, context.Profile));
            return items;
        }

        IScmProvider provider;
        ScmRepository repository;
        try
        {
            provider = gateway.For(project.Scm);
            repository = provider.ParseRepository(project.RepoUrl);
        }
        catch (ScmException e)
        {
            items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.repository", ReadinessStatus.Failed, "scm_unsupported",
                new Dictionary<string, string> { ["error"] = e.Message }));
            return items;
        }

        try
        {
            var remote = await workspaces.InspectRemoteAsync(project.RepoUrl, cancellationToken);
            if (!remote.Branches.Contains(project.DefaultBranch))
            {
                items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.branch", ReadinessStatus.Failed, "branch_missing",
                    new Dictionary<string, string> { ["branch"] = project.DefaultBranch }));
            }
        }
        catch (GitException e)
        {
            items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.branch", ReadinessStatus.Failed, "remote_unreachable", Output: e.Message));
        }

        var publishing = context.Profile.Steps.Publish.Enabled;
        try
        {
            var access = await provider.AccessAsync(repository, cancellationToken);
            items.Add(access is null
                ? new ReadinessItem(ReadinessGroup.Access, "scm.push", ReadinessStatus.Warning, "access_unknown")
                : new ReadinessItem(ReadinessGroup.Access, "scm.push", access.CanPush ? ReadinessStatus.Ok : ReadinessStatus.Failed,
                    access.CanPush ? "can_push" : "cannot_push", new Dictionary<string, string> { ["repo"] = repository.ToString() }));
            if (!publishing)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.pull_requests", ReadinessStatus.Off, "off"));
            }
            else if (access is not null)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.pull_requests",
                    access.CanOpenPullRequests ? ReadinessStatus.Ok : ReadinessStatus.Failed,
                    access.CanOpenPullRequests ? "can_open_pull_requests" : "cannot_open_pull_requests"));
            }
        }
        catch (ScmException e)
        {
            items.Add(new ReadinessItem(ReadinessGroup.Access, "scm.push", ReadinessStatus.Failed, "scm_failed", Output: e.Message));
        }

        if (context.Profile.Tasks.Sources.Contains(TaskSourceKind.GitHub))
        {
            // The result labels are created with the first issue that gets one; the trigger must exist for a person to set it.
            var label = IssueLabelNames.Of(context.Profile.Tasks.Labels).Trigger;
            try
            {
                var exists = await provider.HasLabelAsync(repository, label, cancellationToken);
                items.Add(new ReadinessItem(ReadinessGroup.Access, "intake.github", exists switch
                {
                    true => ReadinessStatus.Ok,
                    false => ReadinessStatus.Warning,
                    null => ReadinessStatus.Warning,
                }, exists switch { true => "label_found", false => "label_missing", null => "access_unknown" },
                    new Dictionary<string, string> { ["label"] = label }));
            }
            catch (ScmException e)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Access, "intake.github", ReadinessStatus.Failed, "scm_failed", Output: e.Message));
            }
        }

        return items;
    }
}
