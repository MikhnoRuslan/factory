using System.Text.Json;
using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;
using Factory.Workspace;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.AgentRunner.Tests;

/// <summary>A claimed step run by a scripted agent: commit, log, tokens, limits, schema rerun, failures, lost lease.</summary>
public sealed class AgentStepRunnerTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Schema = """{"type":"object","required":["verdict"],"properties":{"verdict":{"enum":["done","no_questions","questions","accept","reject"]}}}""";

    private readonly FakeBackend _claude = new(Executor.Claude);
    private readonly FakeBackend _codex = new(Executor.Codex);
    private string _root = null!;
    private string _origin = null!;
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private HumanActionRepository _actions = null!;
    private AgentRunRepository _runs = null!;
    private AgentStepRunner _runner = null!;
    private long _projectId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "factory-ar-" + Guid.NewGuid().ToString("N")[..8]);
        _origin = await CreateOriginAsync(_root);
        _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var options = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(3) };
        var cache = new ProfileCache();
        _broker = new StepBroker(_db, cache, options);
        _engine = new TaskEngine(_db, cache, options);
        _tasks = new TaskRepository(_db);
        _actions = new HumanActionRepository(_db);
        _runs = new AgentRunRepository(_db);
        var projects = new ProjectRepository(_db);
        var git = new WorkspaceManager(new WorkspaceOptions { Root = Path.Combine(_root, "factory") });
        _runner = new AgentStepRunner(
            [_claude, _codex], new FakeContracts(), new StepWorkspaces(git, _broker, _tasks, projects), _broker, _tasks, projects,
            new ProfileRepository(_db), _runs, git,
            new AgentRunnerOptions { DataDirectory = Path.Combine(_root, "data"), Lease = options.Lease, DefaultTimeout = TimeSpan.FromMinutes(1) });
        _projectId = (await projects.AddAsync(
            new NewProject("orders-api", "#5e6ad2", Scm.GitHub, _origin, "main"), ProfileSource.Default,
            ProfileLoader.Defaults().Document!.ToJsonString(), cancellationToken: Ct)).Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Read_only_step_records_log_tokens_limits_and_moves_the_task_on()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn("""{"verdict":"no_questions"}""", RateLimit: new RateLimitInfo([new RateLimitWindow("five_hour", 0.81, "allowed_warning", null), new RateLimitWindow("seven_day", 0.4, "allowed", null)])));

        var result = await RunNextAsync();

        Assert.Equal(StepRunResult.Completed, result);
        var refinement = (await _actions.ListStepRunsAsync(id, Ct))[0];
        Assert.Equal((StepRunStatus.Succeeded, "no_questions"), (refinement.Status, refinement.Verdict));
        Assert.DoesNotContain("commit", refinement.ResultJson, StringComparison.Ordinal);
        Assert.Equal(AgentAccess.ReadOnly, _claude.Requests.Single().Access);
        Assert.Equal("opus-5.5", _claude.Requests.Single().Model);
        Assert.Equal(["Reading the spec", "Read: spec.md"], (await _runs.ListLogsAsync(id, cancellationToken: Ct)).Select(l => l.Text));
        Assert.Equal(1150, await ScalarAsync($"SELECT input_tokens + cache_read_tokens + cache_write_tokens + output_tokens FROM token_usage WHERE task_id = {id}"));
        var limits = await _runs.LatestRateLimitsAsync(Ct);
        Assert.Contains(limits, l => l is { Window: "five_hour", UsedPercent: 81m, Status: "near_limit" });
        Assert.EndsWith($"{refinement.Id}-1.jsonl.gz", await TextAsync($"SELECT raw_log_path FROM step_executions WHERE step_run_id = {refinement.Id}"), StringComparison.Ordinal);
        Assert.Equal(StepKind.Planning, (await _actions.ListStepRunsAsync(id, Ct))[^1].Step.Kind);
    }

    [Fact]
    public async Task Implement_step_commits_its_work_and_the_commit_is_in_the_result()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Implement);
        _claude.Script.Enqueue(new Turn("""{"verdict":"done"}""", WriteFile: ("retry.cs", "class Retry {}")));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        var implement = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Implement);
        var commit = JsonDocument.Parse(implement.ResultJson!).RootElement.GetProperty("commit").GetString();
        Assert.Matches("^[0-9a-f]{40}$", commit);
        Assert.Equal(AgentAccess.Write, _claude.Requests[^1].Access);
        var branch = (await _tasks.GetAsync(id, Ct))!.Branch!;
        Assert.Equal(commit, await GitAsync(Path.Combine(_root, "factory", "repos", $"{_projectId}.git"), "rev-parse", branch));
    }

    [Fact]
    public async Task Answer_off_the_schema_gets_one_rerun_that_is_not_a_new_attempt()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn("""{"status":"done"}"""));
        _claude.Script.Enqueue(new Turn("""{"verdict":"no_questions"}"""));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        Assert.Contains("did not match the required JSON schema", _claude.Requests[1].Prompt, StringComparison.Ordinal);
        Assert.EndsWith("-rerun.jsonl.gz", _claude.Requests[1].RawLogPath, StringComparison.Ordinal);
        Assert.Equal(1, (await _actions.ListStepRunsAsync(id, Ct))[0].Attempt);
    }

    [Fact]
    public async Task Two_answers_off_the_schema_fail_the_attempt()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn("""{"status":"done"}"""));
        _claude.Script.Enqueue(new Turn("""{"verdict":"maybe"}"""));

        Assert.Equal(StepRunResult.Failed, await RunNextAsync());

        var step = (await _actions.ListStepRunsAsync(id, Ct))[0];
        Assert.Equal(StepRunStatus.Queued, step.Status);
        Assert.Contains("did not match the result schema twice", step.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RunOutcome.TimedOut)]
    [InlineData(RunOutcome.AgentError)]
    [InlineData(RunOutcome.ProcessFailed)]
    public async Task Agent_that_did_not_finish_fails_the_attempt(RunOutcome outcome)
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn(null, Outcome: outcome));

        Assert.Equal(StepRunResult.Failed, await RunNextAsync());

        Assert.Contains(outcome.ToString(), (await _actions.ListStepRunsAsync(id, Ct))[0].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelled_task_stops_the_agent_and_nothing_is_recorded()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn("""{"verdict":"no_questions"}""", Delay: TimeSpan.FromSeconds(30)));
        var claim = (await _broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
        var run = _runner.RunAsync(claim, "w1", Ct);
        await _claude.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await _actions.AddAsync(id, HumanActionKind.Cancel, null, "local", Ct);
        await _engine.ApplyHumanActionsAsync(cancellationToken: Ct);

        Assert.Equal(StepRunResult.Lost, await run.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.True(_claude.WasCancelled);
        Assert.Equal(StepRunStatus.Cancelled, (await _actions.ListStepRunsAsync(id, Ct))[0].Status);
    }

    [Fact]
    public async Task Log_lines_with_nul_characters_are_stored()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn("""{"verdict":"no_questions"}""", Extra: "binary\0output"));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        Assert.Contains((await _runs.ListLogsAsync(id, cancellationToken: Ct)), l => l.Text == "binary output");
    }

    [Fact]
    public async Task Critic_runs_on_codex_with_its_model()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Critic);
        _codex.Script.Enqueue(new Turn("""{"verdict":"accept"}"""));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        Assert.Equal(("gpt-6.2-sol", AgentAccess.ReadOnly), (_codex.Requests.Single().Model, _codex.Requests.Single().Access));
    }

    private async Task<long> TaskAsync()
    {
        var (task, _) = await _tasks.AddAsync(new NewTask(_projectId, TaskSource.Jira, $"REF-{Guid.NewGuid():N}", "Add retries", "d"), Ct);
        await _engine.AdmitAllAsync(Ct);
        return task.Id;
    }

    private async Task<StepRunResult> RunNextAsync()
    {
        var claim = await _broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct);
        Assert.NotNull(claim);
        return await _runner.RunAsync(claim, "w1", Ct);
    }

    /// <summary>Runs the steps before <paramref name="kind"/> with success answers.</summary>
    private async Task RunUntilAsync(long taskId, StepKind kind)
    {
        while ((await _actions.ListStepRunsAsync(taskId, Ct))[^1].Step.Kind != kind)
        {
            var next = (await _actions.ListStepRunsAsync(taskId, Ct))[^1].Step;
            var backend = next.Kind is StepKind.Critic or StepKind.Judge ? _codex : _claude;
            backend.Script.Enqueue(new Turn(next.Kind switch
            {
                StepKind.Refinement => """{"verdict":"no_questions"}""",
                StepKind.Critic => """{"verdict":"accept"}""",
                _ => """{"verdict":"done"}""",
            }));
            Assert.Equal(StepRunResult.Completed, await RunNextAsync());
        }
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> TextAsync(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static Task<string> GitAsync(string directory, params string[] arguments) => new GitRunner().RunAsync(directory, arguments, Ct);

    private static async Task<string> CreateOriginAsync(string root)
    {
        var origin = Path.Combine(root, "origin.git");
        var seed = Path.Combine(root, "seed");
        Directory.CreateDirectory(root);
        await GitAsync(root, "init", "--bare", "--quiet", "--initial-branch=main", origin);
        await GitAsync(root, "clone", "--quiet", origin, seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "spec.md"), "# Retries\n", Ct);
        await GitAsync(seed, "checkout", "--quiet", "-b", "main");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init");
        await GitAsync(seed, "push", "--quiet", "origin", "main");
        return origin;
    }

    private sealed record Turn(
        string? Answer, RunOutcome Outcome = RunOutcome.Succeeded, RateLimitInfo? RateLimit = null,
        (string Path, string Content)? WriteFile = null, TimeSpan? Delay = null, string? Extra = null);

    /// <summary>A scripted agent: answers from the script, writes a file, reports log lines, tokens and limits.</summary>
    private sealed class FakeBackend(Executor executor) : IAgentBackend
    {
        public Queue<Turn> Script { get; } = new();
        public List<AgentRequest> Requests { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCancelled { get; private set; }

        public Executor Executor => executor;

        public async Task<AgentResult> RunAsync(AgentRequest request, Action<AgentEvent> onEvent, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var turn = Script.Dequeue();
            onEvent(new AgentEvent(DateTimeOffset.UtcNow, AgentEventKind.Message, "Reading the spec"));
            onEvent(new AgentEvent(DateTimeOffset.UtcNow, AgentEventKind.Tool, "Read: spec.md"));
            if (turn.Extra is not null)
            {
                onEvent(new AgentEvent(DateTimeOffset.UtcNow, AgentEventKind.Message, turn.Extra));
            }

            Started.TrySetResult();
            if (turn.Delay is { } delay)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    WasCancelled = true;
                    return Result(RunOutcome.Cancelled, null, null);
                }
            }

            if (turn.WriteFile is { } file)
            {
                await File.WriteAllTextAsync(Path.Combine(request.WorkDir, file.Path), file.Content, cancellationToken);
            }

            return Result(turn.Outcome, turn.Answer is null ? null : JsonDocument.Parse(turn.Answer).RootElement.Clone(), turn.RateLimit);
        }

        private static AgentResult Result(RunOutcome outcome, JsonElement? answer, RateLimitInfo? limit) => new(
            outcome, outcome == RunOutcome.Succeeded ? 0 : 1, TimeSpan.FromSeconds(1), answer, new TokenUsage(100, 1000, 0, 50), limit,
            "session-1", null, 0.01m, outcome == RunOutcome.Succeeded ? null : $"scripted {outcome}");
    }

    /// <summary>Stands in for T-008: one schema for every step, the verdict read from the answer.</summary>
    private sealed class FakeContracts : IStepContracts
    {
        public Task<StepInvocation> BuildAsync(StepContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new StepInvocation($"Do {context.Claim.Step.ToKey()} for: {context.Task.Title}", Schema));

        public StepVerdict ReadVerdict(StepContext context, JsonElement result) =>
            Enum.Parse<StepVerdict>(result.GetProperty("verdict").GetString()!.Replace("_", "", StringComparison.Ordinal), ignoreCase: true);
    }
}
