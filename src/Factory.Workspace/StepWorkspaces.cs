using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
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
public sealed class StepWorkspaces(WorkspaceManager workspaces, StepBroker broker, TaskRepository tasks, ProjectRepository projects)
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
    /// The task's worktree. A new task's base commit is resolved and stored first, then the worktree is created from
    /// the stored one: whoever creates the worktree, now or after a crash, starts from the same commit.
    /// </summary>
    public async Task<TaskWorkspace> EnsureAsync(long taskId, CancellationToken cancellationToken = default)
    {
        var task = await tasks.GetAsync(taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task {taskId} does not exist.");
        var project = await projects.GetAsync(task.ProjectId, cancellationToken)
            ?? throw new InvalidOperationException($"Project {task.ProjectId} does not exist.");

        var baseCommit = task.BaseCommit;
        if (baseCommit is null)
        {
            var resolved = await workspaces.ResolveBaseAsync(project.Id, project.RepoUrl, project.DefaultBranch, cancellationToken);
            (_, baseCommit) = await tasks.SetWorkspaceAsync(task.Id, WorkspaceManager.BranchName(task.Id), resolved, cancellationToken);
        }

        return await workspaces.EnsureAsync(
            new WorkspaceRequest(project.Id, task.Id, project.RepoUrl, project.DefaultBranch, baseCommit), cancellationToken);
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
        services.AddSingleton<StepWorkspaces>();
        services.AddHostedService<WorkspaceJanitor>();
        return services;
    }
}
