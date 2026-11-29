using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.Orchestrator.Tests;

/// <summary>A migrated database of its own, the queue with a short lease, and helpers to drive tasks by hand.</summary>
public abstract class OrchestratorTest(PostgresFixture postgres) : IAsyncLifetime
{
    protected static readonly Executor[] AllExecutors = [Executor.Claude, Executor.Codex, Executor.Tool];

    internal NpgsqlDataSource DataSource { get; private set; } = null!;
    protected OrchestrationOptions Options { get; private set; } = null!;
    internal StepBroker Broker { get; private set; } = null!;
    protected TaskEngine Engine { get; private set; } = null!;
    protected HumanActionRepository Actions { get; private set; } = null!;
    protected TaskRepository Tasks { get; private set; } = null!;
    protected OrchestratorService Orchestrator { get; private set; } = null!;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected virtual TimeSpan Lease => TimeSpan.FromSeconds(30);

    public virtual async ValueTask InitializeAsync()
    {
        DataSource = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(DataSource).MigrateAsync(Ct);
        Options = new OrchestrationOptions { Lease = Lease, MaxAttempts = 3 };
        var profiles = new ProfileCache();
        Broker = new StepBroker(DataSource, profiles, Options);
        Engine = new TaskEngine(DataSource, profiles, Options);
        Actions = new HumanActionRepository(DataSource);
        Tasks = new TaskRepository(DataSource);
        Orchestrator = new OrchestratorService(
            Engine, Microsoft.Extensions.Options.Options.Create(new OrchestratorOptions()), NullLogger<OrchestratorService>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>A project whose profile is the defaults plus the given factory.yaml lines.</summary>
    protected async Task<long> ProjectAsync(string name, string yaml = "")
    {
        var profile = ProfileLoader.FromYaml("version: 1\n" + yaml);
        Assert.True(profile.IsValid, string.Join("; ", profile.Errors));
        var project = await new ProjectRepository(DataSource).AddAsync(
            new NewProject(name, "#5e6ad2", Scm.GitHub, $"https://github.com/acme/{name}", "main"),
            ProfileSource.Default,
            profile.Document!.ToJsonString(),
            cancellationToken: Ct);
        return project.Id;
    }

    protected async Task<long> TaskAsync(long projectId, TaskSource source = TaskSource.Jira, string title = "task")
    {
        var externalRef = source == TaskSource.Manual ? null : $"REF-{Guid.NewGuid():N}";
        var (task, _) = await Tasks.AddAsync(new NewTask(projectId, source, externalRef, title, "description"), Ct);
        return task.Id;
    }

    protected async Task<FactoryTask> GetTaskAsync(long id) => (await Tasks.GetAsync(id, Ct))!;

    protected Task<IReadOnlyList<StepRun>> StepRunsAsync(long taskId) => Actions.ListStepRunsAsync(taskId, Ct);

    /// <summary>Claims the next step for the task (skipping steps of other tasks is not needed: tests drive one task).</summary>
    protected async Task<ClaimedStep> ClaimAsync(string worker = "w1", params Executor[] executors)
    {
        var claim = await Broker.ClaimAsync(worker, executors.Length == 0 ? AllExecutors : executors, Ct);
        Assert.NotNull(claim);
        return claim;
    }

    /// <summary>Claims and completes the next step with the given verdict; returns the step.</summary>
    protected async Task<StepRef> RunStepAsync(StepVerdict verdict, string? resultJson = null)
    {
        var claim = await ClaimAsync();
        Assert.True(await Broker.CompleteAsync(claim, "w1", verdict, resultJson, Ct));
        return claim.Step;
    }

    /// <summary>Runs steps with success verdicts (or the given ones) until the task stops running.</summary>
    protected async Task<List<StepRef>> RunUntilIdleAsync(long taskId, Func<StepRef, int, StepVerdict>? verdicts = null)
    {
        var path = new List<StepRef>();
        var runs = new Dictionary<StepRef, int>();
        while ((await GetTaskAsync(taskId)).Status == FactoryTaskStatus.Running)
        {
            var claim = await ClaimAsync();
            var run = runs.GetValueOrDefault(claim.Step);
            runs[claim.Step] = run + 1;
            var verdict = verdicts?.Invoke(claim.Step, run) ?? RouteSimulator.Success(claim.Step);
            Assert.True(await Broker.CompleteAsync(claim, "w1", verdict, FakeCommitResult(claim), Ct));
            path.Add(claim.Step);
        }

        return path;
    }

    /// <summary>Code-changing steps report the commit they made, as the agent runner does; rounds are taken by it.</summary>
    protected static string? FakeCommitResult(ClaimedStep claim) =>
        claim.Step.Kind is StepKind.Implement or StepKind.WriteTests
            ? $$"""{"commit":"{{claim.StepRunId.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)}}"}"""
            : null;

    protected Task<HumanAction> ActAsync(long taskId, HumanActionKind kind, JsonObject? payload = null) =>
        Actions.AddAsync(taskId, kind, payload?.ToJsonString(), "local", Ct);

    /// <summary>Records an action and lets the orchestrator apply it (and admit what can run).</summary>
    protected async Task<HumanAction> ApplyAsync(long taskId, HumanActionKind kind, JsonObject? payload = null)
    {
        var action = await ActAsync(taskId, kind, payload);
        await Orchestrator.RunOnceAsync(Ct);
        return (await Actions.GetAsync(action.Id, Ct))!;
    }

    protected async Task<long> ScalarAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
