using Factory.Data;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Verification.Readiness;

/// <summary>
/// Runs a project's readiness check (T-035): fetches the head of its default branch into a clean worktree, runs every
/// registered <see cref="IReadinessCheck"/> on it in order, and keeps the items. A check that crashes becomes a failed
/// item of its own; the others still run. No agent is called.
/// </summary>
public sealed partial class ReadinessRunner(
    ProjectCheckRepository checks,
    ProjectRepository projects,
    ProfileRepository profiles,
    WorkspaceManager workspaces,
    TestServices services,
    VerificationOptions options,
    IEnumerable<IReadinessCheck> parts,
    ILogger<ReadinessRunner> logger,
    ProjectFilesRepository? projectFiles = null)
{
    /// <summary>Runs the oldest asked-for check; false when none waits.</summary>
    public async Task<bool> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        if (await checks.ClaimAsync(cancellationToken) is not { } check)
        {
            return false;
        }

        var version = check.ProfileVersion;
        string? commit = null;
        try
        {
            var project = await projects.GetAsync(check.ProjectId, cancellationToken)
                ?? throw new InvalidOperationException($"Project {check.ProjectId} is gone.");
            var current = await profiles.GetCurrentAsync(project.Id, cancellationToken)
                ?? throw new InvalidOperationException($"Project {project.Id} has no profile.");
            version = current.Version;
            var profile = ProfileLoader.FromJson(current.ProfileJson).Profile
                ?? throw new InvalidOperationException($"Stored profile {current.Version} of project {project.Id} is invalid.");

            var items = new List<ReadinessItem>();
            var progress = new Progress(checks, project.Id, items, logger);
            var ordered = parts.OrderBy(p => p.Order).ToList();
            // Fetching and checking out the base is the first part's work as the screen sees it: a slow clone shows there.
            if (ordered.Count > 0)
            {
                await progress.ReportAsync(ordered[0].FirstGroup, [], cancellationToken);
            }
            commit = await workspaces.ResolveBaseAsync(project.Id, project.RepoUrl, project.DefaultBranch, cancellationToken);
            await using (await workspaces.LockBaseAsync(project.Id, commit, options.BaselineLockTimeout, cancellationToken))
            {
                try
                {
                    var checkout = await workspaces.EnsureBaseAsync(project.Id, project.RepoUrl, commit, cancellationToken);
                    var context = new ReadinessContext(
                        project, profile, checkout.Path, commit, services.ProjectName(project.Id, "readiness"), await StoredFilesAsync(project.Id, cancellationToken),
                        progress.ReportAsync);
                    foreach (var part in ordered)
                    {
                        try
                        {
                            await progress.ReportAsync(part.FirstGroup, [], cancellationToken);
                            items.AddRange(await part.CheckAsync(context, cancellationToken));
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            LogPartCrashed(e, part.GetType().Name, project.Id);
                            items.Add(new ReadinessItem(ReadinessGroup.Profile, "check:" + part.GetType().Name, ReadinessStatus.Failed, "check_crashed",
                                new Dictionary<string, string> { ["error"] = e.Message }));
                        }
                    }
                }
                finally
                {
                    await workspaces.RemoveBaseAsync(project.Id, commit, CancellationToken.None);
                }
            }

            await checks.FinishAsync(project.Id, version, commit, ReadinessJson.Write(items), null, CancellationToken.None);
            var verdict = ReadinessVerdict.Of(items);
            LogChecked(project.Id, verdict);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(e, check.ProjectId);
            await checks.FinishAsync(check.ProjectId, version, commit, null, e.Message, CancellationToken.None);
        }

        return true;
    }

    /// <summary>The latest stored files of a project on the factory source (T-036); null when it reads its checkout.</summary>
    private async Task<ProjectFileTree?> StoredFilesAsync(long projectId, CancellationToken cancellationToken)
    {
        if (projectFiles is null || await projectFiles.GetSourceAsync(projectId, cancellationToken) != FilesSource.Factory)
        {
            return null;
        }

        return await projectFiles.GetVersionAsync(projectId, cancellationToken: cancellationToken) is { } version
            ? await projectFiles.GetFilesAsync(projectId, version.Version, cancellationToken)
            : ProjectFileTree.Empty;
    }

    /// <summary>
    /// What the screen sees of a running check: the items of the parts that ended plus what the running part found, the
    /// group it checks now and the groups it left. Not being able to write it does not stop the check.
    /// </summary>
    private sealed class Progress(ProjectCheckRepository checks, long projectId, List<ReadinessItem> ended, ILogger logger)
    {
        private readonly List<ReadinessGroup> _checked = [];
        private ReadinessGroup? _running;

        public async Task ReportAsync(ReadinessGroup group, IReadOnlyList<ReadinessItem> found, CancellationToken cancellationToken)
        {
            if (_running is { } previous && previous != group && !_checked.Contains(previous))
            {
                _checked.Add(previous);
            }

            _running = group;
            try
            {
                await checks.ProgressAsync(projectId, ReadinessJson.Write(new ReadinessProgress(group, [.. _checked], [.. ended, .. found])), cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogProgressFailed(logger, e, projectId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record how far the readiness check of project {ProjectId} got")]
    private static partial void LogProgressFailed(ILogger logger, Exception exception, long projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checked project {ProjectId}: {Verdict}")]
    private partial void LogChecked(long projectId, ReadinessStatus verdict);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The readiness check {Part} of project {ProjectId} crashed")]
    private partial void LogPartCrashed(Exception exception, string part, long projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The readiness check of project {ProjectId} could not run")]
    private partial void LogFailed(Exception exception, long projectId);
}

public sealed record ReadinessWorkerOptions
{
    public bool Enabled { get; init; } = true;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>Runs asked-for readiness checks one at a time; at start, asks again for those a stopped factory left running.</summary>
public sealed partial class ReadinessWorker(ReadinessRunner runner, ProjectCheckRepository checks, ReadinessWorkerOptions options, ILogger<ReadinessWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        try
        {
            await checks.RequeueRunningAsync(stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogCrashed(e);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await runner.RunPendingAsync(stoppingToken))
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogCrashed(e);
            }

            await Task.Delay(options.PollInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The readiness worker failed; it tries again")]
    private partial void LogCrashed(Exception exception);
}

public static class ReadinessServiceCollectionExtensions
{
    /// <summary>
    /// The readiness check (T-035): its runner, worker and the gates' part; the SCM and the agent runner add their own
    /// parts. Needs Factory DB, the workspaces and verification registered.
    /// </summary>
    public static IServiceCollection AddFactoryReadiness(this IServiceCollection services, ReadinessWorkerOptions? worker = null)
    {
        services.AddSingleton(worker ?? new ReadinessWorkerOptions());
        services.TryAddSingleton<ProjectCheckRepository>();
        services.TryAddSingleton<ProjectRepository>();
        services.TryAddSingleton<ProfileRepository>();
        services.TryAddSingleton<ProjectFilesRepository>();
        services.AddSingleton<IReadinessCheck, GateReadiness>();

        services.AddSingleton<ReadinessRunner>();
        services.AddHostedService<ReadinessWorker>();
        return services;
    }
}
