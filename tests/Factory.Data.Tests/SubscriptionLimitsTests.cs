using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Limits;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;

namespace Factory.Data.Tests;

/// <summary>Subscription limits (T-028): the budget over the readings, the limits panel and steps that wait for a limit.</summary>
public sealed class SubscriptionLimitsTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private static readonly Executor[] Agents = [Executor.Claude, Executor.Codex];

    private AgentRunRepository _runs = null!;
    private TaskRepository _tasks = null!;
    private TaskEngine _engine = null!;
    private StepBroker _broker = null!;
    private SubscriptionLimits _limits = null!;
    private long _projectId;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var options = new OrchestrationOptions { MaxAttempts = 2 };
        var cache = new ProfileCache();
        _runs = new AgentRunRepository(DataSource);
        _tasks = new TaskRepository(DataSource);
        _engine = new TaskEngine(DataSource, cache, options);
        _broker = new StepBroker(DataSource, cache, options);
        _limits = new SubscriptionLimits(DataSource, _runs, new SubscriptionBudgetOptions { BudgetPercent = 90m }, TimeProvider.System);
        _projectId = (await new ProjectRepository(DataSource).AddAsync(
            TestData.Project("orders-api"), ProfileSource.Default, ProfileLoader.Defaults().Document!.ToJsonString(), cancellationToken: Ct)).Id;
    }

    [Fact]
    public async Task Without_readings_nothing_waits()
    {
        var snapshot = await _limits.GetAsync(Ct);

        Assert.Empty(await _limits.PausedExecutorsAsync(Ct));
        Assert.Equal((BudgetState.Open, 0L, 90m), (snapshot.Claude.Budget, snapshot.Codex.TokensToday, snapshot.BudgetPercent));
        Assert.Empty(snapshot.Claude.Windows);
    }

    [Fact]
    public async Task Window_over_the_budget_pauses_the_provider_and_shows_the_waiting_tasks()
    {
        var taskId = await TaskAsync();
        var claim = (await _broker.ClaimAsync("w1", Agents, Ct))!;
        await _runs.AddTokenUsageAsync(taskId, claim.ExecutionId, new TokenUsageRecord("claude", "opus", 100, 1000, 0, 50, null), Ct);
        await _runs.AddTokenUsageAsync(taskId, claim.ExecutionId, new TokenUsageRecord("codex", "gpt-6.2-sol", 300, 0, 0, 20, null), Ct);
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "five_hour", 40m, "allowed", reset.AddHours(-1)), Ct);
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "five_hour", 100m, "blocked", reset), Ct);
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "seven_day", 30m, "allowed", reset.AddDays(3)), Ct);
        Assert.True(await _broker.DeferAsync(claim, "w1", "claude subscription limit", Ct));

        var snapshot = await _limits.GetAsync(Ct);

        Assert.Equal([Executor.Claude], await _limits.PausedExecutorsAsync(Ct));
        Assert.Equal(LimitStatus.Blocked, snapshot.Claude.Budget.Status);
        Assert.Equal(("five_hour", reset.ToUnixTimeSeconds()), (snapshot.Claude.Budget.PausedBy, snapshot.Claude.Budget.ResumesAt!.Value.ToUnixTimeSeconds()));
        Assert.Equal(["five_hour", "seven_day"], snapshot.Claude.Windows.Select(w => w.Window));
        Assert.Equal(100m, snapshot.Claude["five_hour"]!.UsedPercent);
        Assert.Equal([taskId], snapshot.Claude.WaitingTaskIds);
        Assert.Equal((1150L, 320L), (snapshot.Claude.TokensToday, snapshot.Codex.TokensToday));
        Assert.Equal((BudgetState.Open, 0), (snapshot.Codex.Budget, snapshot.Codex.WaitingTaskIds.Count));
    }

    [Fact]
    public async Task Older_reading_stored_late_does_not_reopen_a_blocked_window()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "five_hour", 100m, "blocked", reset), Ct);
        // A long session read 50% before the block and finished later.
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "five_hour", 50m, "allowed", reset), Ct);

        Assert.Equal([Executor.Claude], await _limits.PausedExecutorsAsync(Ct));

        // The next window instance is newer whatever its use.
        await _runs.AddRateLimitAsync(new RateLimitReading("claude", "five_hour", 3m, "allowed", reset.AddHours(5)), Ct);
        Assert.Empty(await _limits.PausedExecutorsAsync(Ct));
    }

    [Fact]
    public async Task Execution_stopped_by_the_limit_does_not_use_up_an_attempt()
    {
        var taskId = await TaskAsync();
        var first = (await _broker.ClaimAsync("w1", Agents, Ct))!;

        Assert.True(await _broker.DeferAsync(first, "w1", "claude subscription limit", Ct));
        Assert.Equal(StepRunStatus.Queued, (await ListStepsAsync(taskId))[0].Status);
        Assert.Equal("rate_limited", await TextAsync($"SELECT outcome FROM step_executions WHERE id = {first.ExecutionId}"));
        Assert.Equal("step_waits_for_limit", await TextAsync($"SELECT kind FROM task_events WHERE task_id = {taskId} ORDER BY id DESC LIMIT 1"));

        // Two executions, one of them stopped by the limit: the failure of the second is not the last of two attempts.
        var second = (await _broker.ClaimAsync("w1", Agents, Ct))!;
        Assert.Equal((2, 1, false), (second.Attempt, second.LimitWaits, _broker.IsLastAttempt(second)));
        Assert.True(await _broker.FailAsync(second, "w1", "crash", Ct));
        Assert.Equal(FactoryTaskStatus.Running, (await _tasks.GetAsync(taskId, Ct))!.Status);

        var third = (await _broker.ClaimAsync("w1", Agents, Ct))!;
        Assert.True(_broker.IsLastAttempt(third));
        Assert.True(await _broker.FailAsync(third, "w1", "crash", Ct));
        Assert.Equal(FactoryTaskStatus.Stopped, (await _tasks.GetAsync(taskId, Ct))!.Status);
    }

    [Fact]
    public async Task Only_the_owner_defers_a_step()
    {
        await TaskAsync();
        var claim = (await _broker.ClaimAsync("w1", Agents, Ct))!;

        Assert.False(await _broker.DeferAsync(claim, "w2", "claude subscription limit", Ct));
        Assert.Equal("lost_lease", await TextAsync($"SELECT outcome FROM step_executions WHERE id = {claim.ExecutionId}"));
    }

    private async Task<long> TaskAsync()
    {
        var (task, _) = await _tasks.AddAsync(new NewTask(_projectId, TaskSource.Jira, $"REF-{Guid.NewGuid():N}", "Add retries", "d"), Ct);
        await _engine.AdmitAllAsync(Ct);
        return task.Id;
    }

    private Task<IReadOnlyList<StepRun>> ListStepsAsync(long taskId) => new HumanActionRepository(DataSource).ListStepRunsAsync(taskId, Ct);

    private async Task<string> TextAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }
}
