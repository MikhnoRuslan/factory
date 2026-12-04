using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.AgentRunner.Agents;
using Factory.AgentRunner.Memory;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Limits;
using Factory.Domain.Memory;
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
    private const string Schema = """{"type":"object","required":["verdict"],"properties":{"verdict":{"enum":["done","no_questions","questions","accept","reject","pass","fail"]}}}""";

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
            new AgentRunnerOptions { DataDirectory = Path.Combine(_root, "data"), Lease = options.Lease, DefaultTimeout = TimeSpan.FromMinutes(1) },
            new StepMemory(git, new AgentRunnerOptions { DataDirectory = Path.Combine(_root, "data") }));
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
    public async Task Learnings_keep_only_evidence_that_holds_and_a_grounded_contradiction_flags_its_fact()
    {
        var memory = new MemoryRepository(_db);
        var fact = await memory.AddAsync(_projectId, new FactInput(FactType.Command, "Tests", "Tests run with `make test`.", []), "local", Ct);
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Implement);
        var answer = $$"""
            {"verdict":"done","memory_cited":["{{FactIds.Format(fact.Id)}}","M-999"],"learnings":[
              {"kind":"fact","type":"convention","area":"Retries","text":"Retry policies live in `retry.cs`.","scope":["retry.cs"],"fact_id":null,"note":null,
               "evidence":[{"kind":"code","ref":"retry.cs:1","quote":"class Retry"},{"kind":"doc","ref":"../outside.md","quote":"whatever"}]},
              {"kind":"fact","type":"pitfall","area":"Retries","text":"Retries are probably slow.","scope":[],"fact_id":null,"note":null,
               "evidence":[{"kind":"doc","ref":"spec.md","quote":"nothing like this"}]},
              {"kind":"contradiction","type":null,"area":"Tests","text":"","scope":[],"fact_id":"{{FactIds.Format(fact.Id)}}","note":"The spec says retries.",
               "evidence":[{"kind":"doc","ref":"spec.md","quote":"# Retries"}]}
            ]}
            """;
        _claude.Script.Enqueue(new Turn(answer, WriteFile: ("retry.cs", "class Retry {}\n")));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        var candidates = await memory.CandidatesAsync(id, pendingOnly: true, Ct);
        Assert.Equal(["Retry policies live in `retry.cs`.", "Retries are probably slow."], candidates.Select(c => c.Text));
        Assert.Equal([new Evidence(EvidenceKind.Code, "retry.cs:1", "class Retry")], candidates[0].Evidence);
        Assert.Empty(candidates[1].Evidence);
        Assert.Equal((FactSourceKind.Agent, StepKind.Implement), (candidates[0].Source.Kind, candidates[0].Source.Step!.Value));
        var flagged = (await memory.GetAsync(fact.Id, Ct))!;
        Assert.Equal((FactStatus.Stale, 1), (flagged.Status, flagged.Cited));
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
    public async Task Agent_stopped_by_the_subscription_limit_waits_without_using_up_an_attempt()
    {
        var id = await TaskAsync();
        var reset = DateTimeOffset.UtcNow.AddHours(3);
        _claude.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, RateLimit: new RateLimitInfo([new RateLimitWindow("five_hour", 1.0, "rejected", reset)])));

        Assert.Equal(StepRunResult.WaitingForLimit, await RunNextAsync());

        var step = (await _actions.ListStepRunsAsync(id, Ct))[0];
        Assert.Equal(StepRunStatus.Queued, step.Status);
        Assert.Contains("subscription limit", step.Error, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync($"SELECT limit_waits FROM step_runs WHERE id = {step.Id}"));
        Assert.Contains(await _runs.LatestRateLimitsAsync(Ct), l => l is { Window: "five_hour", Status: "blocked" });
    }

    [Fact]
    public async Task Planning_waits_for_the_limit_and_keeps_the_plan_it_has()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Planning);
        _claude.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, RateLimit: new RateLimitInfo([new RateLimitWindow("seven_day", 1.0, "rejected", null)])));
        _codex.Script.Enqueue(new Turn("""{"verdict":"done","plan":2}"""));

        Assert.Equal(StepRunResult.WaitingForLimit, await RunNextAsync());

        var planning = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Planning);
        Assert.Equal((StepRunStatus.Queued, 1L), (planning.Status, await ScalarAsync($"SELECT limit_waits FROM step_runs WHERE id = {planning.Id}")));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM plan_drafts WHERE step_run_id = {planning.Id} AND author = 'second'"));
    }

    [Fact]
    public async Task Codex_out_of_credits_waits_for_the_limit_it_told_only_in_its_error()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Planning);
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","plan":1}"""));
        _codex.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, ErrorKind: ProviderErrorKind.Limit,
            Error: "You've run out of credits. Try again in 2 hours."));

        Assert.Equal(StepRunResult.WaitingForLimit, await RunNextAsync());

        var planning = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Planning);
        Assert.Equal((StepRunStatus.Queued, 1L), (planning.Status, await ScalarAsync($"SELECT limit_waits FROM step_runs WHERE id = {planning.Id}")));
        var window = Assert.Single(await _runs.LatestRateLimitsAsync(Ct), l => l.Window == ProviderErrors.LimitWindow);
        Assert.Equal("blocked", window.Status);
        Assert.InRange(window.ResetsAt!.Value, DateTimeOffset.UtcNow.AddMinutes(110), DateTimeOffset.UtcNow.AddMinutes(130));
    }

    [Fact]
    public async Task Provider_outage_waits_a_short_while_without_using_up_an_attempt()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, ErrorKind: ProviderErrorKind.Transient, Error: "API Error: 529 Overloaded"));

        Assert.Equal(StepRunResult.WaitingForLimit, await RunNextAsync());

        var step = (await _actions.ListStepRunsAsync(id, Ct))[0];
        Assert.Equal(StepRunStatus.Queued, step.Status);
        Assert.Contains("provider unavailable", step.Error, StringComparison.Ordinal);
        Assert.Contains(await _runs.LatestRateLimitsAsync(Ct), l => l is { Window: ProviderErrors.UnavailableWindow, Status: "blocked" });
    }

    [Fact]
    public async Task Login_error_fails_the_attempt_and_records_no_limit()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, ErrorKind: ProviderErrorKind.Auth, Error: "Invalid API key · Please run /login"));

        Assert.Equal(StepRunResult.Failed, await RunNextAsync());

        Assert.DoesNotContain(await _runs.LatestRateLimitsAsync(Ct), l => l.Window is ProviderErrors.LimitWindow or ProviderErrors.UnavailableWindow);
        Assert.Contains("/login", (await _actions.ListStepRunsAsync(id, Ct))[0].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answer_cut_off_at_the_output_limit_is_asked_again_shorter_in_the_same_attempt()
    {
        var id = await TaskAsync();
        _claude.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError, ErrorKind: ProviderErrorKind.Truncated,
            Error: "Claude's response exceeded the 32000 output token maximum"));
        _claude.Script.Enqueue(new Turn("""{"verdict":"no_questions"}"""));

        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        Assert.Equal(2, _claude.Requests.Count);
        Assert.Contains("cut off", _claude.Requests[1].Prompt, StringComparison.Ordinal);
        Assert.EndsWith("-shorter.jsonl.gz", _claude.Requests[1].RawLogPath, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM step_executions WHERE step_run_id = {(await _actions.ListStepRunsAsync(id, Ct))[0].Id}"));
        Assert.All(_claude.Requests, r => Assert.Equal(TimeSpan.FromMinutes(10), r.IdleTimeout));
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

        Assert.Equal(("gpt-6.2-sol", AgentAccess.ReadOnly), (_codex.Requests[^1].Model, _codex.Requests[^1].Access));
    }

    [Fact]
    public async Task Security_review_runs_read_only_on_codex_and_without_publish_pr_pushes_the_branch_once_it_passes()
    {
        var document = ProfileLoader.Defaults().Document!.DeepClone().AsObject();
        document["steps"]!["publish"] = new JsonObject { ["enabled"] = false };
        var projects = new ProjectRepository(_db);
        var origin = await CreateOriginAsync(Path.Combine(_root, "branch-ready"));
        _projectId = (await projects.AddAsync(
            new NewProject("docs-portal", "#5e6ad2", Scm.GitHub, origin, "main"), ProfileSource.Default, document.ToJsonString(), cancellationToken: Ct)).Id;
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Acceptance);
        var acceptance = (await _broker.ClaimAsync("acceptance", [Executor.Tool], [StepKind.Acceptance], Ct))!;
        Assert.True(await _broker.CompleteAsync(acceptance, "acceptance", StepVerdict.Pass, """{"passed":true}""", Ct));
        var branch = (await _tasks.GetAsync(id, Ct))!.Branch!;

        // A failed review sends the change to a fix and pushes nothing.
        _codex.Script.Enqueue(new Turn("""{"verdict":"fail"}"""));
        Assert.Equal(StepRunResult.Completed, await RunNextAsync());
        Assert.Equal(("gpt-6.2-sol", AgentAccess.ReadOnly), (_codex.Requests[^1].Model, _codex.Requests[^1].Access));
        Assert.Equal(StepKind.Implement, (await _actions.ListStepRunsAsync(id, Ct))[^1].Step.Kind);
        Assert.NotEqual(0, (await new GitRunner().TryRunAsync(_root, ["--git-dir", origin, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], Ct)).ExitCode);

        await RunUntilAsync(id, StepKind.Acceptance);
        acceptance = (await _broker.ClaimAsync("acceptance", [Executor.Tool], [StepKind.Acceptance], Ct))!;
        Assert.True(await _broker.CompleteAsync(acceptance, "acceptance", StepVerdict.Pass, """{"passed":true}""", Ct));
        _codex.Script.Enqueue(new Turn("""{"verdict":"pass"}"""));
        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal((FactoryTaskStatus.Done, TaskOutcome.BranchReady), (task.Status, task.Outcome));
        Assert.Equal(await GitAsync(_root, "--git-dir", Path.Combine(_root, "factory", "repos", $"{_projectId}.git"), "rev-parse", $"refs/heads/{branch}"),
            await GitAsync(_root, "--git-dir", origin, "rev-parse", $"refs/heads/{branch}"));
    }

    [Theory]
    [InlineData("implement", true)]
    [InlineData("acceptance", true)]
    [InlineData("security_review", false)]
    [InlineData("release_notes", false)]
    public void Custom_agent_steps_after_the_security_review_only_read(string after, bool writes)
    {
        var profile = ProfileLoader.Defaults().Profile! with
        {
            CustomSteps = [new CustomStepSettings { Name = "touch", After = after, Kind = CustomStepKind.Agent }],
        };

        Assert.Equal(writes, AgentStepRunner.WritesCode(StepRef.Custom("touch"), profile));
    }

    [Fact]
    public async Task Planning_writes_two_plans_at_once_and_merges_them()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Planning);
        var planOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","plan":1}""", Gate: planOne));
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","merged":true}"""));
        _codex.Script.Enqueue(new Turn("""{"verdict":"done","plan":2}"""));

        // Plan 2 is kept while plan 1 is still running: the plans run side by side.
        var run = RunNextAsync();
        for (var i = 0; i < 300 && await ScalarAsync($"SELECT count(*) FROM plan_drafts WHERE task_id = {id} AND author = 'second'") == 0; i++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.False(run.IsCompleted);
        planOne.SetResult();
        Assert.Equal(StepRunResult.Completed, await run.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM plan_drafts WHERE task_id = {id} AND author = 'second'"));

        var planning = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Planning);
        using var result = JsonDocument.Parse(planning.ResultJson!);
        Assert.True(result.RootElement.GetProperty("merged").GetBoolean());
        var drafts = result.RootElement.GetProperty("drafts").EnumerateArray().ToList();
        Assert.Equal(["fable-5.2", "gpt-6.2-astra"], drafts.Select(d => d.GetProperty("model").GetString()));
        Assert.Equal([1, 2], drafts.Select(d => d.GetProperty("plan").GetProperty("plan").GetInt32()));
        Assert.EndsWith("-plan1.jsonl.gz", _claude.Requests[^2].RawLogPath, StringComparison.Ordinal);
        Assert.EndsWith("-plan2.jsonl.gz", _codex.Requests[0].RawLogPath, StringComparison.Ordinal);
        Assert.EndsWith("-synthesis.jsonl.gz", _claude.Requests[^1].RawLogPath, StringComparison.Ordinal);
        Assert.Contains("""{"verdict":"done","plan":2}""", _claude.Requests[^1].Prompt, StringComparison.Ordinal);
        Assert.Equal(("fable-5.2", "fable-5.2"), (_claude.Requests[^2].Model, _claude.Requests[^1].Model));
        Assert.Contains(await _runs.ListLogsAsync(id, cancellationToken: Ct), l => l.Text == "[plan 2] Read: spec.md");
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM plan_drafts WHERE step_run_id = {planning.Id}"));
    }

    [Fact]
    public async Task Failed_plan_is_retried_alone_and_the_other_one_is_kept()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Planning);
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","plan":1}"""));
        _codex.Script.Enqueue(new Turn(null, Outcome: RunOutcome.AgentError));

        Assert.Equal(StepRunResult.Failed, await RunNextAsync());
        Assert.Contains("plan 2 (gpt-6.2-astra) AgentError", (await _actions.ListStepRunsAsync(id, Ct))[^1].Error, StringComparison.Ordinal);

        var claudeBefore = _claude.Requests.Count;
        _codex.Script.Enqueue(new Turn("""{"verdict":"done","plan":2}"""));
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","merged":true}"""));
        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        // Only the synthesis ran on Claude the second time: plan 1 came from the first attempt.
        Assert.Equal(claudeBefore + 1, _claude.Requests.Count);
        Assert.StartsWith("Merge ", _claude.Requests[^1].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Last_attempt_merges_the_plan_there_is()
    {
        var id = await TaskAsync();
        await RunUntilAsync(id, StepKind.Planning);
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","plan":1}"""));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            _codex.Script.Enqueue(new Turn(null, Outcome: RunOutcome.TimedOut));
        }

        Assert.Equal(StepRunResult.Failed, await RunNextAsync());
        Assert.Equal(StepRunResult.Failed, await RunNextAsync());
        _claude.Script.Enqueue(new Turn("""{"verdict":"done","merged":true}"""));
        Assert.Equal(StepRunResult.Completed, await RunNextAsync());

        var planning = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Planning);
        using var result = JsonDocument.Parse(planning.ResultJson!);
        var second = result.RootElement.GetProperty("drafts")[1];
        Assert.Equal(JsonValueKind.Null, second.GetProperty("plan").ValueKind);
        Assert.Contains("TimedOut", second.GetProperty("error").GetString(), StringComparison.Ordinal);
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
            if (next.Kind == StepKind.Planning)
            {
                // Two plans and a synthesis (T-034).
                _claude.Script.Enqueue(new Turn("""{"verdict":"done"}"""));
                _codex.Script.Enqueue(new Turn("""{"verdict":"done"}"""));
            }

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
        (string Path, string Content)? WriteFile = null, TimeSpan? Delay = null, string? Extra = null, TaskCompletionSource? Gate = null,
        ProviderErrorKind ErrorKind = ProviderErrorKind.None, string? Error = null);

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
            if (turn.Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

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

            return Result(turn.Outcome, turn.Answer is null ? null : JsonDocument.Parse(turn.Answer).RootElement.Clone(), turn.RateLimit) with
            {
                ErrorKind = turn.ErrorKind,
                Error = turn.Error ?? (turn.Outcome == RunOutcome.Succeeded ? null : $"scripted {turn.Outcome}"),
            };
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

        public Task<StepInvocation> BuildSynthesisAsync(StepContext context, IReadOnlyList<PlanDraft> drafts, CancellationToken cancellationToken) =>
            Task.FromResult(new StepInvocation($"Merge {string.Join(" + ", drafts.Select(d => d.PlanJson))}", Schema));

        public StepVerdict ReadVerdict(StepContext context, JsonElement result) =>
            Enum.Parse<StepVerdict>(result.GetProperty("verdict").GetString()!.Replace("_", "", StringComparison.Ordinal), ignoreCase: true);
    }
}
