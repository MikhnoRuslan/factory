using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.AgentRunner.Memory;

/// <summary>
/// Project memory after a task (ADR-0018): an ended task's own candidates are collected once (human answers and
/// decisions, acceptance findings), then its pending candidates are filed: a guess without evidence is dropped without
/// asking anyone, the rest go to the curator and through the rules of <see cref="MemoryRules"/>. Nothing here changes
/// the task. While Claude is paused by its subscription limit, candidates wait.
/// </summary>
public sealed partial class MemoryWorker(
    MemoryRepository memory,
    TaskRepository tasks,
    HumanActionRepository steps,
    AcceptanceReportRepository reports,
    IMemoryCurator curator,
    SubscriptionLimits limits,
    MemoryOptions options,
    ILogger<MemoryWorker> logger) : BackgroundService
{
    private const int Batch = 20;

    /// <summary>One pass: harvests ended tasks, then files the candidates of ended tasks. Returns how many tasks were filed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        // One task's failure is logged and does not hold up the others.
        foreach (var taskId in await memory.TasksToHarvestAsync(Batch, cancellationToken))
        {
            try
            {
                await HarvestAsync(taskId, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogTaskFailed(taskId, e);
            }
        }

        var filed = 0;
        foreach (var taskId in await memory.TasksToCurateAsync(Batch, cancellationToken))
        {
            try
            {
                filed += await CurateAsync(taskId, cancellationToken) ? 1 : 0;
            }
            catch (CuratorUnavailableException e)
            {
                LogCuratorUnavailable(taskId, e.Message);
                break;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogTaskFailed(taskId, e);
            }
        }

        return filed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogPassFailed(e);
            }

            await Task.Delay(options.Interval, stoppingToken);
        }
    }

    private async Task HarvestAsync(long taskId, CancellationToken cancellationToken)
    {
        var task = await tasks.GetAsync(taskId, cancellationToken);
        if (task is null)
        {
            return;
        }

        var candidates = MemoryHarvest.Candidates(
            task, await tasks.ListEventsAsync(taskId, cancellationToken), await steps.ListStepRunsAsync(taskId, cancellationToken),
            await reports.ListAsync(taskId, cancellationToken));
        await memory.HarvestAsync(taskId, candidates, cancellationToken);
    }

    /// <summary>
    /// Drops the task's guesses, then files up to <see cref="MemoryOptions.MaxCandidates"/> of the rest with the curator;
    /// what is left waits for the next pass. True when the curator filed something.
    /// </summary>
    private async Task<bool> CurateAsync(long taskId, CancellationToken cancellationToken)
    {
        var candidates = await memory.CandidatesAsync(taskId, pendingOnly: true, cancellationToken);
        if (candidates.Count == 0)
        {
            return false;
        }

        var projectId = candidates[0].ProjectId;
        var guesses = candidates.Where(c => c.Evidence.Count == 0).Select(c => (c, (CuratorDecision?)null)).ToList();
        if (guesses.Count > 0)
        {
            await memory.ApplyAsync(projectId, guesses, cancellationToken);
        }

        var grounded = candidates.Where(c => c.Evidence.Count > 0).Take(Math.Max(1, options.MaxCandidates)).ToList();
        if (grounded.Count == 0)
        {
            return guesses.Count > 0;
        }

        if ((await limits.PausedExecutorsAsync(cancellationToken)).Contains(Executor.Claude))
        {
            // The rest waits for the limit window to reset.
            return false;
        }

        var active = (await memory.ListAsync(projectId, cancellationToken))
            .Where(f => f.Status == FactStatus.Active)
            .OrderByDescending(f => f.Cited).ThenByDescending(f => f.Id)
            .Take(options.MaxFacts)
            .ToList();
        var filed = await curator.CurateAsync(taskId, grounded, active, cancellationToken);
        await memory.ApplyAsync(projectId, [.. grounded.Select((c, i) => (c, (CuratorDecision?)filed[i]))], cancellationToken);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory curator could not file task {TaskId} now: {Reason}; will retry")]
    private partial void LogCuratorUnavailable(long taskId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Project memory of task {TaskId} failed; will retry")]
    private partial void LogTaskFailed(long taskId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Project memory pass failed; will retry")]
    private partial void LogPassFailed(Exception exception);
}

public static class MemoryServiceCollectionExtensions
{
    /// <summary>
    /// Project memory: what steps are given and what their answers teach, the curator, the lint and their workers. Needs <c>AddFactoryAgentRunner</c>
    /// (the Claude backend and the runner options) registered.
    /// </summary>
    public static IServiceCollection AddFactoryMemory(this IServiceCollection services, MemoryOptions? options = null)
    {
        services.AddSingleton(options ?? new MemoryOptions());
        services.TryAddSingleton<MemoryRepository>();
        services.TryAddSingleton<TaskRepository>();
        services.TryAddSingleton<AcceptanceReportRepository>();
        services.TryAddSingleton<ProjectRepository>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StepMemory>();
        services.AddSingleton<MemoryContext>();
        services.AddSingleton<MemorySession>();
        services.AddSingleton<IMemoryCurator, AgentCurator>();
        services.AddSingleton<IMemoryLintModel, AgentLintModel>();
        services.AddSingleton<MemoryLinter>();
        services.AddHostedService<MemoryWorker>();
        services.AddHostedService<MemoryLintWorker>();
        return services;
    }
}
