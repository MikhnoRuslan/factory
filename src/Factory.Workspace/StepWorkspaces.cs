using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Workspace;

/// <summary>
/// A worktree ready for a claimed step, with the task lock held. Dispose it when the step is over (completed, failed
/// or abandoned) and only after the agent's processes are gone.
/// </summary>
public sealed class PreparedStep(TaskWorkspace workspace, IAsyncDisposable taskLock) : IAsyncDisposable
{
    public TaskWorkspace Workspace { get; } = workspace;

    public ValueTask DisposeAsync() => taskLock.DisposeAsync();
}

/// <summary>
/// The worktree side of running a step (ADR-0013, PoC-3): before a claimed step runs, the task's worktree exists, a
/// retry is reset to the commit its first attempt started from, and that start commit is recorded.
/// </summary>
public sealed class StepWorkspaces(
    WorkspaceManager workspaces, StepBroker broker, TaskRepository tasks, ProjectRepository projects, ProfileRepository? profiles = null)
{
    /// <summary>
    /// Takes the task lock and gets the worktree for a claimed step. Returns null when the worker no longer owns the
    /// step: a stale worker that wakes up after its lease was taken must not touch the worktree of the next attempt,
    /// so ownership is checked under the task lock before the reset.
    /// </summary>
    public async Task<PreparedStep?> PrepareAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken = default)
    {
        var taskLock = await workspaces.LockTaskAsync(claim.ProjectId, claim.TaskId, cancellationToken);
        try
        {
            if (!await broker.HeartbeatAsync(claim, worker, cancellationToken))
            {
                await taskLock.DisposeAsync();
                return null;
            }

            var workspace = await EnsureAsync(claim.TaskId, cancellationToken);

            // A retry after a crash starts clean: whatever the dead attempt changed, committed or left behind goes away.
            if (claim.Attempt > 1 && claim.StartCommit is { } start)
            {
                await workspaces.ResetAsync(workspace, start, cancellationToken);
            }
            else if ((await tasks.GetAsync(claim.TaskId, cancellationToken))?.ResetTo is { } target)
            {
                // A round was taken (its commit) or the work restarted (the base commit): the next step starts there.
                await workspaces.ResetAsync(workspace, target, cancellationToken);
                await tasks.ClearResetAsync(claim.TaskId, target, cancellationToken);
            }

            var head = await workspaces.HeadAsync(workspace, cancellationToken);
            if (!await broker.RecordStartCommitAsync(claim, worker, head, cancellationToken))
            {
                await taskLock.DisposeAsync();
                return null;
            }

            return new PreparedStep(workspace, taskLock);
        }
        catch
        {
            await taskLock.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The task's worktree. A new task's base commit and branch name are chosen and stored first, then the worktree is
    /// created from the stored ones: whoever creates the worktree, now or after a crash, starts from the same commit on
    /// the same branch.
    /// </summary>
    public async Task<TaskWorkspace> EnsureAsync(long taskId, CancellationToken cancellationToken = default)
    {
        var task = await tasks.GetAsync(taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task {taskId} does not exist.");
        var project = await projects.GetAsync(task.ProjectId, cancellationToken)
            ?? throw new InvalidOperationException($"Project {task.ProjectId} does not exist.");

        var (branch, baseCommit) = (task.Branch, task.BaseCommit);
        if (baseCommit is null)
        {
            var resolved = await workspaces.ResolveBaseAsync(project.Id, project.RepoUrl, project.DefaultBranch, cancellationToken);
            (branch, baseCommit) = await ChooseBranchAsync(task, project, resolved, cancellationToken);
        }

        var workspace = await workspaces.EnsureAsync(
            new WorkspaceRequest(project.Id, task.Id, project.RepoUrl, project.DefaultBranch, baseCommit, branch), cancellationToken);
        return workspace with { PushedCommit = task.PushedCommit };
    }

    /// <summary>
    /// Pushes the task branch (<see cref="WorkspaceManager.PushAsync"/>) and records the pushed commit, which the next
    /// push expects to find on the remote. Throws <see cref="BranchConflictException"/> when someone else moved the branch.
    /// </summary>
    public async Task<string> PushAsync(TaskWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var commit = await workspaces.PushAsync(workspace, cancellationToken);
        await tasks.SetPushedAsync(workspace.TaskId, commit, cancellationToken);
        return commit;
    }

    /// <summary>
    /// The branch name of a new task (T-047): the name it asks for, or the first free one with a suffix when a branch of
    /// that name exists on the remote, in the factory's clone or at another task of the project. Stored together with
    /// the base commit; what another worker stored first wins.
    /// </summary>
    private async Task<(string Branch, string BaseCommit)> ChooseBranchAsync(
        FactoryTask task, Project project, string baseCommit, CancellationToken cancellationToken)
    {
        var desired = TaskBranches.Desired(task.Source, task.ExternalRef, task.BranchRequest, await TemplateAsync(task, cancellationToken), task.Id);
        for (var attempt = 1; attempt <= TaskBranches.MaxSuffix; attempt++)
        {
            var name = TaskBranches.Candidate(desired, attempt);
            var use = TaskBranches.Use(name, await tasks.ListBranchesAsync(project.Id, task.Id, cancellationToken)) switch
            {
                BranchUse.Free => await workspaces.BranchUseAsync(project.Id, project.RepoUrl, name, cancellationToken),
                var known => known,
            };
            if (use == BranchUse.Blocked && desired != TaskBranches.Default(task.Id))
            {
                // A branch the name would be under (feature for feature/ABC-1): no suffix helps, the default name may.
                desired = TaskBranches.Default(task.Id);
                attempt = 0;
                continue;
            }

            if (use != BranchUse.Free)
            {
                continue;
            }

            // Null: another task took the name between the check and the update.
            if (await tasks.SetWorkspaceAsync(task.Id, name, baseCommit, cancellationToken) is { } stored)
            {
                return stored;
            }
        }

        throw new InvalidOperationException($"No free branch name for task {task.Id}: '{desired}' and {TaskBranches.MaxSuffix - 1} suffixed names are taken.");
    }

    /// <summary>The <c>release.branch</c> template of the profile version the task runs with; the default without one.</summary>
    private async Task<string> TemplateAsync(FactoryTask task, CancellationToken cancellationToken)
    {
        if (task.Source == TaskSource.Manual || profiles is null || task.ProfileVersion is not { } version)
        {
            return TaskBranches.DefaultTemplate;
        }

        var stored = await profiles.GetVersionAsync(task.ProjectId, version, cancellationToken);
        return (stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile?.Release.Branch) ?? TaskBranches.DefaultTemplate;
    }
}

/// <summary>
/// Removes worktrees of tasks that ended (done, stopped, cancelled) or no longer exist; branches stay for the PR and
/// for history. Also removes what is left of deleted projects (their clone and folders). Runs on every machine that
/// holds worktrees.
/// </summary>
public sealed partial class WorkspaceJanitor(
    WorkspaceManager workspaces, TaskRepository tasks, ILogger<WorkspaceJanitor> logger, ProjectRepository? projects = null) : BackgroundService
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>One sweep; returns how many worktrees were removed.</summary>
    public async Task<int> CleanAsync(CancellationToken cancellationToken)
    {
        var removed = await CleanDeletedProjectsAsync(cancellationToken);
        var present = workspaces.ListWorktrees();
        if (present.Count == 0)
        {
            return removed;
        }

        var statuses = await tasks.GetStatusesAsync([.. present.Select(w => w.TaskId)], cancellationToken);
        foreach (var (projectId, taskId) in present)
        {
            var ended = !statuses.TryGetValue(taskId, out var status)
                || status is FactoryTaskStatus.Done or FactoryTaskStatus.Stopped or FactoryTaskStatus.Cancelled;
            if (!ended)
            {
                continue;
            }

            try
            {
                // Skipped while someone still works in it (the agent of a just cancelled task); the next sweep retries.
                if (await workspaces.TryRemoveAsync(projectId, taskId, cancellationToken))
                {
                    removed++;
                }
            }
            catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
            {
                // A file held open (antivirus, an editor) must not stop the sweep; the next one retries.
                LogRemoveFailed(e, taskId);
            }
        }

        return removed;
    }

    /// <summary>
    /// Folders of projects deleted from the factory: the delete removes them at once unless a worktree was still in use
    /// or a file was held open. Counts the projects cleaned up.
    /// </summary>
    private async Task<int> CleanDeletedProjectsAsync(CancellationToken cancellationToken)
    {
        if (projects is null)
        {
            return 0;
        }

        var removed = 0;
        foreach (var projectId in workspaces.ListProjectFolders())
        {
            if (await projects.GetAsync(projectId, cancellationToken) is not null)
            {
                continue;
            }

            try
            {
                if (await workspaces.RemoveProjectAsync(projectId, cancellationToken))
                {
                    removed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogProjectRemoveFailed(e, projectId);
            }
        }

        return removed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var removed = await CleanAsync(stoppingToken);
                if (removed > 0)
                {
                    LogRemoved(removed);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogSweepFailed(e);
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} worktrees of ended tasks")]
    private partial void LogRemoved(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not remove the worktree of task {TaskId}; will retry")]
    private partial void LogRemoveFailed(Exception exception, long taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not remove the folders of deleted project {ProjectId}; will retry")]
    private partial void LogProjectRemoveFailed(Exception exception, long projectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Worktree cleanup failed; will retry")]
    private partial void LogSweepFailed(Exception exception);
}

public static class WorkspaceServiceCollectionExtensions
{
    /// <summary>
    /// Task worktrees under <paramref name="options"/>.Root and their cleanup; needs Factory DB registered. Git uses the
    /// registered <see cref="IGitCredentials"/> (the SCM gateway's), or the machine's credentials without one.
    /// </summary>
    public static IServiceCollection AddFactoryWorkspaces(this IServiceCollection services, Func<IServiceProvider, WorkspaceOptions> options)
    {
        services.AddSingleton(options);
        services.AddSingleton(provider => new WorkspaceManager(provider.GetRequiredService<WorkspaceOptions>(), provider.GetService<IGitCredentials>()));
        services.AddSingleton<TaskRepository>();
        services.AddSingleton<ProjectRepository>();
        services.AddSingleton<ProfileRepository>();
        services.AddSingleton<StepWorkspaces>();
        services.AddHostedService<WorkspaceJanitor>();
        return services;
    }
}
