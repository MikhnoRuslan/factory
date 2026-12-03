using System.Text.RegularExpressions;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Factory.Api.Api;

/// <summary>
/// Projects (T-021): list, inspect a repository before connecting it, connect it with its profile (ADR-0009), delete it
/// from the factory (the repository stays as it is).
/// </summary>
public static partial class ProjectEndpoints
{
    private static readonly HashSet<string> Reserved = ["new", "settings"];

    public static void MapProjectEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects", ListAsync);
        api.MapPost("/projects/inspect", InspectAsync);
        api.MapPost("/projects", CreateAsync);
        api.MapDelete("/projects/{id}", DeleteAsync);
    }

    /// <summary>
    /// 204 once the project is gone from the factory: its data, then its clone and worktrees on this machine. 409
    /// <c>project_has_active_tasks</c> while a task is not finished, <c>project_check_running</c> while its readiness check runs.
    /// </summary>
    private static async Task<IResult> DeleteAsync(
        string id, ProjectRepository projects, WorkspaceManager git, LiveEvents live, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        var deletion = await projects.DeleteAsync(projectId, cancellationToken);
        switch (deletion.Outcome)
        {
            case ProjectDeleteOutcome.NotFound:
                throw ApiException.NotFound("project_unknown", id);
            case ProjectDeleteOutcome.ActiveTasks:
                throw ApiException.Conflict("project_has_active_tasks", new Dictionary<string, object> { ["count"] = deletion.ActiveTasks });
            case ProjectDeleteOutcome.CheckRunning:
                throw ApiException.Conflict("project_check_running");
        }

        // The data is gone already, so a client that leaves does not stop the cleanup. What stays (a worktree still in
        // use, a file held open on Windows) is removed by WorkspaceJanitor later; ids of later projects never match it.
        try
        {
            await git.RemoveProjectAsync(projectId, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
        {
            LogFoldersLeft(loggers.CreateLogger(typeof(ProjectEndpoints).FullName!), projectId, e);
        }

        await live.SendAsync(new LiveEventDto("project_deleted", ProjectId: id), cancellationToken);
        return Results.NoContent();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Project {ProjectId} was deleted, but its folders on this machine were not; the janitor retries")]
    private static partial void LogFoldersLeft(ILogger logger, long projectId, Exception exception);

    private static async Task<IReadOnlyList<ProjectDto>> ListAsync(ProjectRepository projects, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var list = new List<ProjectDto>();
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            list.Add(await ViewAsync(project, profiles, cancellationToken));
        }

        return list;
    }

    public static async Task<ProjectDto> ViewAsync(Project project, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var current = await profiles.GetCurrentAsync(project.Id, cancellationToken);
        var profile = current is null ? null : ProfileLoader.FromJson(current.ProfileJson).Profile;
        return new ProjectDto(
            TaskViews.Id(project.Id), project.Name, project.Color, DbValues.Scm.ToDb(project.Scm),
            profile?.Release.Merge == MergePolicy.AutoMerge ? "auto_merge" : "pr_only", profile?.Tasks.MaxParallel ?? 1,
            project.RepoUrl, project.DefaultBranch);
    }

    public sealed record InspectInput(string RepoUrl);

    private static async Task<RepositoryInfoDto> InspectAsync(
        InspectInput input, ProjectRepository projects, WorkspaceManager git, IOptions<FactoryOptions> factory, CancellationToken cancellationToken)
    {
        var (url, scm, name) = Normalize(input.RepoUrl, factory.Value.Mode == FactoryMode.Local);
        await RequireNotConnectedAsync(projects, url, cancellationToken);
        var (remote, snapshot) = await ReadAsync(git, url, null, readFiles: false, cancellationToken);
        return new RepositoryInfoDto(url, DbValues.Scm.ToDb(scm), name, remote.DefaultBranch, remote.Branches,
            snapshot.FactoryFiles.ContainsKey(FactoryFolder.ProfileFile), snapshot.HasAgentsMd);
    }

    private static async Task<IResult> CreateAsync(
        NewProjectInput input, ProjectRepository projects, ProfileRepository profiles, MemoryRepository memory, WorkspaceManager git,
        IOptions<FactoryOptions> factory, LiveEvents live, ProjectCheckRepository checks, CancellationToken cancellationToken)
    {
        var (url, scm, _) = Normalize(input.RepoUrl, factory.Value.Mode == FactoryMode.Local);
        var name = input.Name?.Trim() ?? "";
        if (!ProjectName().IsMatch(name))
        {
            throw ApiException.Invalid("project_name_invalid", new Dictionary<string, object> { ["name"] = name });
        }

        if (Reserved.Contains(name))
        {
            throw ApiException.Invalid("project_name_reserved", new Dictionary<string, object> { ["name"] = name });
        }

        if (input.MaxParallel is < 1 or > 5)
        {
            throw ApiException.Invalid("parallel_range", new Dictionary<string, object> { ["min"] = 1, ["max"] = 5 });
        }

        await RequireNotConnectedAsync(projects, url, cancellationToken);
        var (remote, snapshot) = await ReadAsync(git, url, input.DefaultBranch, readFiles: input.ProfileSource == "repo", cancellationToken);
        if (!remote.Branches.Contains(input.DefaultBranch))
        {
            throw ApiException.Invalid("branch_missing", new Dictionary<string, object> { ["branch"] = input.DefaultBranch });
        }

        // An imported profile brings its own release policy and capacity; the form's apply to the default profile only.
        ProfileResult profile;
        string? commit = null;
        ProfileSource source;
        if (input.ProfileSource == "repo")
        {
            if (!snapshot.FactoryFiles.ContainsKey(FactoryFolder.ProfileFile))
            {
                throw ApiException.Invalid("factory_profile_missing");
            }

            var imported = ProfileImport.Import(new FactoryFolder(snapshot.Commit, snapshot.FactoryFiles));
            if (imported.Errors.Count > 0)
            {
                throw ApiException.Invalid("profile_invalid", new Dictionary<string, object>
                {
                    ["errors"] = string.Join("; ", imported.Errors.Take(5).Select(e => $"{e.Path}: {e.Code}")),
                });
            }

            profile = ProfileLoader.FromJson(imported.Document!.ToJsonString());
            commit = snapshot.Commit;
            source = ProfileSource.Repo;
        }
        else
        {
            var document = ProfileDocument.Defaults();
            document["tasks"]!["max_parallel"] = input.MaxParallel;
            document["release"]!["merge"] = input.MergePolicy == "auto_merge" ? "auto_merge" : "pr_only";

            // A local working copy has no pull requests: its tasks end with their branch pushed into it (branch_ready).
            if (scm == Domain.Scm.Local)
            {
                document["steps"]!["publish"]!["enabled"] = false;
            }
            profile = ProfileLoader.FromJson(document.ToJsonString());
            source = ProfileSource.Default;
        }

        Project created;
        try
        {
            created = await projects.AddAsync(
                new NewProject(name, input.Color, scm, url, input.DefaultBranch), source, profile.Document!.ToJsonString(), commit, cancellationToken);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Checked again by the database: two requests at once must not connect one repository or name twice.
            if (e.ConstraintName == "projects_name_key")
            {
                throw ApiException.Conflict("project_exists", new Dictionary<string, object> { ["name"] = name });
            }

            await RequireNotConnectedAsync(projects, url, cancellationToken);
            throw;
        }

        // The repository's own .factory/memory.md comes with its .factory/ (ADR-0018); the default profile ignores .factory/.
        if (input.ProfileSource == "repo" && snapshot.FactoryFiles.TryGetValue(MemoryMarkdown.FileName, out var markdown))
        {
            await memory.ImportAsync(created.Id, MemoryMarkdown.Read(markdown), cancellationToken);
        }

        // A new project is checked at once (T-035): the human sees what will not work before the first task.
        await checks.RequestAsync(created.Id, (await profiles.GetCurrentAsync(created.Id, cancellationToken))?.Version ?? 1, cancellationToken);

        // Open pages list the projects: they reload on this event, as on any profile change.
        await live.ProfileUpdatedAsync(created.Id, cancellationToken);
        return Results.Created($"/api/projects/{created.Id}", await ViewAsync(created, profiles, cancellationToken));
    }

    /// <summary>One repository is connected once, whatever the case of its URL; the message names the project that has it.</summary>
    private static async Task RequireNotConnectedAsync(ProjectRepository projects, string url, CancellationToken cancellationToken)
    {
        var existing = (await projects.ListAsync(cancellationToken)).FirstOrDefault(p => string.Equals(p.RepoUrl, url, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            throw ApiException.Conflict("repo_already_connected", new Dictionary<string, object> { ["name"] = existing.Name });
        }
    }

    private static async Task<(RemoteRepository Remote, RemoteSnapshot Snapshot)> ReadAsync(
        WorkspaceManager git, string url, string? branch, bool readFiles, CancellationToken cancellationToken)
    {
        try
        {
            var remote = await git.InspectRemoteAsync(url, cancellationToken);
            var target = branch is not null && remote.Branches.Contains(branch) ? branch : remote.DefaultBranch;
            var snapshot = target.Length == 0
                ? new RemoteSnapshot("", new Dictionary<string, string>(), false)
                : await git.ReadRemoteAsync(url, target, readFiles, cancellationToken: cancellationToken);
            return (remote, snapshot);
        }
        catch (InvalidDataException e)
        {
            throw ApiException.Invalid("profile_invalid", new Dictionary<string, object> { ["errors"] = e.Message });
        }
        catch (Exception e) when (e is GitException or ArgumentException)
        {
            throw ApiException.Invalid("repo_unreachable");
        }
    }

    /// <summary>
    /// <c>https://host/owner/repo[.git]</c> and <c>git@host:owner/repo[.git]</c> on GitHub or Bitbucket become the https
    /// form; in local mode a path to a repository on this machine is taken as it is, as a local working copy (T-039).
    /// </summary>
    public static (string Url, Domain.Scm Scm, string Name) Normalize(string? repoUrl, bool allowLocal)
    {
        var text = repoUrl?.Trim() ?? "";
        var match = HttpsUrl().Match(text) is { Success: true } https ? https : SshUrl().Match(text);
        if (match.Success && !DotsOnly().IsMatch(match.Groups["owner"].Value) && !DotsOnly().IsMatch(match.Groups["repo"].Value))
        {
            var host = match.Groups["host"].Value.ToLowerInvariant();
            var repo = match.Groups["repo"].Value;
            return ($"https://{host}/{match.Groups["owner"].Value}/{repo}", host == "github.com" ? Domain.Scm.GitHub : Domain.Scm.Bitbucket, repo.ToLowerInvariant());
        }

        // A local path, never a network share: those would reach other machines past the GitHub/Bitbucket allowlist.
        if (allowLocal && Path.IsPathFullyQualified(text) && !text.StartsWith(@"\\", StringComparison.Ordinal) && !text.StartsWith("//", StringComparison.Ordinal)
            && Directory.Exists(text))
        {
            var name = Path.GetFileName(text.TrimEnd('/', '\\'));
            return (text, Domain.Scm.Local, (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name).ToLowerInvariant());
        }

        throw ApiException.Invalid("repo_url_invalid");
    }

    [GeneratedRegex(@"^https://(?:www\.)?(?<host>github\.com|bitbucket\.org)/(?<owner>[\w.-]+)/(?<repo>[\w.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex HttpsUrl();

    [GeneratedRegex(@"^git@(?<host>github\.com|bitbucket\.org):(?<owner>[\w.-]+)/(?<repo>[\w.-]+?)(?:\.git)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SshUrl();

    [GeneratedRegex(@"^\.+$")]
    private static partial Regex DotsOnly();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial Regex ProjectName();
}
