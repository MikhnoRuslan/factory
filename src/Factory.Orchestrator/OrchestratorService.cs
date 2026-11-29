using Factory.Data.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator;

/// <summary>The <c>Factory:Orchestrator</c> configuration section.</summary>
public sealed class OrchestratorOptions
{
    public const string Section = "Factory:Orchestrator";

    /// <summary>Off in tests that only need the API; on in a factory that runs tasks.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often pending human actions, dead workers and free slots are checked.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Lease of a claimed step (ADR-0001: 30–60 s); workers send heartbeats several times per lease.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Executions a step gets before its task fails.</summary>
    public int MaxAttempts { get; set; } = 3;
}

/// <summary>
/// The Orchestrator loop: applies human actions, fails tasks whose step killed every worker, and admits queued tasks
/// (new ones from the API and intake, and ones returning from a human). Step results move tasks on their own, in the
/// worker's transaction (<see cref="StepBroker.CompleteAsync"/>).
/// </summary>
public sealed partial class OrchestratorService(
    TaskEngine engine, IOptions<OrchestratorOptions> options, ILogger<OrchestratorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            LogDisabled();
            return;
        }

        LogStarted(options.Value.PollInterval, options.Value.Lease);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // A database outage must not kill the loop: the next round retries.
                LogRoundFailed(e);
            }

            await Task.Delay(options.Value.PollInterval, stoppingToken);
        }
    }

    /// <summary>One round of the loop; public for tests that drive the orchestrator step by step.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var actions = await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
        var failed = await engine.FailExhaustedStepsAsync(cancellationToken);
        var admitted = await engine.AdmitAllAsync(cancellationToken);
        if (actions + failed + admitted > 0)
        {
            LogRound(actions, failed, admitted);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Orchestrator is off (Factory:Orchestrator:Enabled = false)")]
    private partial void LogDisabled();

    [LoggerMessage(Level = LogLevel.Information, Message = "Orchestrator started: poll {PollInterval}, step lease {Lease}")]
    private partial void LogStarted(TimeSpan pollInterval, TimeSpan lease);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {Actions} human actions, failed {Failed} tasks with dead steps, admitted {Admitted} tasks")]
    private partial void LogRound(int actions, int failed, int admitted);

    [LoggerMessage(Level = LogLevel.Error, Message = "Orchestrator round failed; retrying")]
    private partial void LogRoundFailed(Exception exception);
}

public static class OrchestratorServiceCollectionExtensions
{
    /// <summary>The queue, the engine and the Orchestrator loop; needs an <c>NpgsqlDataSource</c> registered.</summary>
    public static IServiceCollection AddFactoryOrchestrator(this IServiceCollection services)
    {
        services.AddOptions<OrchestratorOptions>().BindConfiguration(OrchestratorOptions.Section);
        services.AddSingleton(provider =>
        {
            var configured = provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value;
            return new OrchestrationOptions { Lease = configured.Lease, MaxAttempts = configured.MaxAttempts };
        });
        services.AddSingleton<ProfileCache>();
        services.AddSingleton<StepBroker>();
        services.AddSingleton<TaskEngine>();
        services.AddSingleton<HumanActionRepository>();
        services.AddHostedService<OrchestratorService>();
        return services;
    }
}
