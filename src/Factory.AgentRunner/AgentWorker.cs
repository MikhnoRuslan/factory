using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain.Limits;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.AgentRunner;

public sealed record AgentWorkerOptions
{
    /// <summary>Off in tests that only need the API (<c>Factory:AgentRunner:Enabled</c>).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Agent steps this process runs at once; each holds a CLI session and a worktree.</summary>
    public int Concurrency { get; init; } = 2;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// The Agent Runner loop: claims steps of the executors it has backends for (Claude Code, Codex) and runs them. It
/// stays off until step contracts are registered (T-008): without them there is no prompt or schema to run with. A
/// provider over the factory's subscription budget gets no new steps: they wait in the queue until its window resets
/// (T-028).
/// </summary>
public sealed partial class AgentWorker(
    IServiceProvider services, StepBroker broker, SubscriptionLimits limits, AgentWorkerOptions options, ILogger<AgentWorker> logger) : BackgroundService
{
    private readonly string _id = $"{Environment.MachineName}-agent-{Guid.NewGuid().ToString("N")[..6]}";
    private static readonly Domain.Pipeline.StepKind[] NotPlanning =
        [.. Enum.GetValues<Domain.Pipeline.StepKind>().Where(k => k != Domain.Pipeline.StepKind.Planning)];

    private string _paused = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        if (services.GetService<IStepContracts>() is null)
        {
            LogNoContracts();
            return;
        }

        var runner = services.GetRequiredService<AgentStepRunner>();
        LogStarted(_id, options.Concurrency, runner.Executors);
        await Task.WhenAll(Enumerable.Range(1, options.Concurrency).Select(slot => RunSlotAsync(runner, $"{_id}-{slot}", stoppingToken)));
    }

    private async Task RunSlotAsync(AgentStepRunner runner, string worker, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimedStep? claim = null;
            try
            {
                var (executors, kinds) = await AvailableAsync(runner, stoppingToken);
                claim = executors.Count == 0 ? null : await broker.ClaimAsync(worker, executors, kinds, stoppingToken);
                if (claim is null)
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                    continue;
                }

                LogClaimed(worker, claim.Step, claim.TaskId, claim.Attempt);
                var result = await runner.RunAsync(claim, worker, stoppingToken);
                LogFinished(worker, claim.Step, claim.TaskId, result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutting down: the step's lease expires and another worker retries it from its start commit.
                return;
            }
            catch (Exception e)
            {
                LogStepCrashed(e, worker);
                if (claim is not null)
                {
                    await TryFailAsync(claim, worker, e);
                }

                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }

    /// <summary>
    /// What may start now: the executors not paused by the subscription budget. While any provider is paused Planning
    /// waits too: its second plan and synthesis may run on the paused provider whatever the step's own executor is.
    /// </summary>
    private async Task<(IReadOnlyCollection<Domain.Pipeline.Executor> Executors, IReadOnlyCollection<Domain.Pipeline.StepKind>? Kinds)> AvailableAsync(
        AgentStepRunner runner, CancellationToken cancellationToken)
    {
        var paused = await limits.PausedExecutorsAsync(cancellationToken);
        var names = string.Join(", ", paused.Order());
        if (Interlocked.Exchange(ref _paused, names) != names)
        {
            if (names.Length > 0)
            {
                LogLimitPause(names, limits.Options.BudgetPercent);
            }
            else
            {
                LogLimitResume();
            }
        }

        return paused.Count == 0
            ? (runner.Executors, null)
            : ([.. runner.Executors.Where(e => !paused.Contains(e))], NotPlanning);
    }

    private async Task TryFailAsync(ClaimedStep claim, string worker, Exception error)
    {
        try
        {
            // A branch someone else moved is not fixed by a retry: the task stops for a human (T-047).
            await (error is BranchConflictException
                ? broker.FailAsync(claim, worker, error.Message, Domain.Pipeline.StopCode.BranchConflict, CancellationToken.None)
                : broker.FailAsync(claim, worker, $"{error.GetType().Name}: {error.Message}", CancellationToken.None));
        }
        catch (Exception e)
        {
            // The lease expires and the step is retried anyway.
            LogStepCrashed(e, worker);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent worker is off: no step contracts are registered (T-008)")]
    private partial void LogNoContracts();

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent worker {Worker} started: {Concurrency} slots for {Executors}")]
    private partial void LogStarted(string worker, int concurrency, IReadOnlyCollection<Domain.Pipeline.Executor> executors);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} took {Step} of task {TaskId} (attempt {Attempt})")]
    private partial void LogClaimed(string worker, Domain.Pipeline.StepRef step, long taskId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} finished {Step} of task {TaskId}: {Result}")]
    private partial void LogFinished(string worker, Domain.Pipeline.StepRef step, long taskId, StepRunResult result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "New steps of {Executors} wait: a subscription window is over the factory's budget of {Budget}%")]
    private partial void LogLimitPause(string executors, decimal budget);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscription limits are within the budget again: steps go on")]
    private partial void LogLimitResume();

    [LoggerMessage(Level = LogLevel.Error, Message = "{Worker} failed to run a step")]
    private partial void LogStepCrashed(Exception exception, string worker);
}

public static class AgentWorkerServiceCollectionExtensions
{
    /// <summary>
    /// Claude Code and Codex backends, the step runner, the subscription budget and the agent worker. Needs Factory DB, the orchestrator queue
    /// (<c>AddFactoryOrchestrator</c>) and the workspaces (<c>AddFactoryWorkspaces</c>) registered.
    /// </summary>
    public static IServiceCollection AddFactoryAgentRunner(
        this IServiceCollection services,
        Func<IServiceProvider, AgentOptions> agents,
        Func<IServiceProvider, AgentRunnerOptions> runner,
        AgentWorkerOptions? worker = null)
    {
        // The host may register its own budget (configuration) before this call.
        services.TryAddSingleton(new SubscriptionBudgetOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SubscriptionLimits>();
        services.AddSingleton(agents);
        services.AddSingleton(runner);
        services.AddSingleton(worker ?? new AgentWorkerOptions());
        services.AddSingleton<IAgentBackend, ClaudeCodeBackend>();
        services.AddSingleton<IAgentBackend, CodexBackend>();
        services.AddSingleton<ProfileRepository>();
        services.TryAddSingleton<ProjectFilesRepository>();
        services.AddSingleton<AgentRunRepository>();
        services.AddSingleton<HumanActionRepository>();
        services.AddSingleton<IStepContracts, Steps.StepContracts>();
        // Built on demand: it needs IStepContracts, which arrive with T-008; the worker asks for it only when they exist.
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<AgentStepRunner>(provider));
        services.AddSingleton<Factory.Domain.Readiness.IReadinessCheck, Agents.AgentReadiness>();
        services.AddHostedService<AgentWorker>();
        return services;
    }
}
