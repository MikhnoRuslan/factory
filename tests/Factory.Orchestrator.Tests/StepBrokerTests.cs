using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Testing;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Orchestrator.Tests;

/// <summary>Claiming, leases and step results (ADR-0001).</summary>
public sealed class StepBrokerTests(PostgresFixture postgres) : OrchestratorTest(postgres)
{
    [Fact]
    public async Task Admitted_task_queues_its_first_step_with_the_current_profile()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);

        Assert.Equal(1, await Engine.AdmitAllAsync(Ct));

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Running, 1), (task.Status, task.ProfileVersion));
        var step = Assert.Single(await StepRunsAsync(id));
        Assert.Equal((Refinement, "Refinement", Executor.Claude, "opus-5.5", StepRunStatus.Queued), (step.Step, step.Name, step.Executor, step.Model, step.Status));
    }

    [Fact]
    public async Task Workers_claim_only_steps_of_their_executors()
    {
        var project = await ProjectAsync("orders-api");
        await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        Assert.Null(await Broker.ClaimAsync("verification", [Executor.Tool], Ct));
        var claim = await Broker.ClaimAsync("agent-runner", [Executor.Claude, Executor.Codex], Ct);

        Assert.Equal((Refinement, 1), (claim!.Step, claim.Attempt));
        Assert.Null(await Broker.ClaimAsync("agent-runner-2", [Executor.Claude], Ct));
    }

    [Fact]
    public async Task Happy_path_matches_the_simulated_route_and_opens_a_pr()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        var path = await RunUntilIdleAsync(id);

        var expected = RouteSimulator.Run(new TaskPipeline(new PipelineOptions()), TaskSource.Jira, (s, _) => RouteSimulator.Success(s));
        Assert.Equal(expected.Path, path);
        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Done, TaskOutcome.PrOpen), (task.Status, task.Outcome));
        Assert.NotNull(task.FinishedAt);
    }

    [Fact]
    public async Task Steps_carry_round_and_fix_numbers()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        await RunUntilIdleAsync(id, (s, run) => s.Kind switch
        {
            StepKind.Critic when run == 0 => StepVerdict.Reject,
            StepKind.Acceptance when run == 0 => StepVerdict.Fail,
            _ => RouteSimulator.Success(s),
        });

        var implements = (await StepRunsAsync(id)).Where(r => r.Step == Implement).Select(r => (r.Round, r.Fix));
        Assert.Equal([(1, (int?)null), (2, null), (2, 1)], implements);
    }

    [Fact]
    public async Task Late_result_of_a_worker_that_lost_its_lease_is_discarded()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        var stalled = await ClaimAsync("w1");
        await ExpireLeaseAsync(stalled.StepRunId);

        var takeover = await ClaimAsync("w2");
        var late = await Broker.CompleteAsync(stalled, "w1", StepVerdict.NoQuestions, cancellationToken: Ct);

        Assert.False(late);
        Assert.False(await Broker.HeartbeatAsync(stalled, "w1", Ct));
        Assert.Equal((stalled.StepRunId, 2), (takeover.StepRunId, takeover.Attempt));
        Assert.True(await Broker.CompleteAsync(takeover, "w2", StepVerdict.NoQuestions, cancellationToken: Ct));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM step_executions WHERE step_run_id = {stalled.StepRunId} AND outcome = 'committed'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM step_executions WHERE step_run_id = {stalled.StepRunId} AND outcome = 'lost_lease'"));
        Assert.Equal(Planning, (await StepRunsAsync(id))[^1].Step);
    }

    [Fact]
    public async Task Old_claim_of_a_worker_cannot_touch_its_newer_claim_of_the_same_step()
    {
        var project = await ProjectAsync("orders-api");
        await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        var old = await ClaimAsync("w1");
        await ExpireLeaseAsync(old.StepRunId);

        // The same worker name after a restart claims the step again.
        var current = await ClaimAsync("w1");

        Assert.False(await Broker.HeartbeatAsync(old, "w1", Ct));
        Assert.False(await Broker.FailAsync(old, "w1", "late error", Ct));
        Assert.False(await Broker.CompleteAsync(old, "w1", StepVerdict.NoQuestions, cancellationToken: Ct));
        Assert.True(await Broker.CompleteAsync(current, "w1", StepVerdict.NoQuestions, cancellationToken: Ct));
    }

    [Fact]
    public async Task Heartbeat_keeps_the_lease()
    {
        var project = await ProjectAsync("orders-api");
        await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        var claim = await ClaimAsync("w1");

        Assert.True(await Broker.HeartbeatAsync(claim, "w1", Ct));
        Assert.False(await Broker.HeartbeatAsync(claim, "w2", Ct));
        Assert.Null(await Broker.ClaimAsync("w2", AllExecutors, Ct));
    }

    [Fact]
    public async Task Failed_step_is_retried_then_fails_the_task()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        for (var attempt = 1; attempt <= Options.MaxAttempts; attempt++)
        {
            var claim = await ClaimAsync();
            Assert.Equal(attempt, claim.Attempt);
            Assert.True(await Broker.FailAsync(claim, "w1", "claude exited with code 1", Ct));
        }

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Stopped, TaskOutcome.Stopped, StopCode.StepFailed), (task.Status, task.Outcome, task.StopCode));
        Assert.Contains("claude exited with code 1", task.StopReason, StringComparison.Ordinal);
        Assert.Equal(StepRunStatus.Failed, Assert.Single(await StepRunsAsync(id)).Status);
    }

    [Fact]
    public async Task Step_that_killed_every_worker_fails_the_task()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        for (var attempt = 1; attempt <= Options.MaxAttempts; attempt++)
        {
            var claim = await ClaimAsync($"w{attempt}");
            await ExpireLeaseAsync(claim.StepRunId);
        }

        Assert.Null(await Broker.ClaimAsync("w9", AllExecutors, Ct));
        Assert.Equal(1, await Engine.FailExhaustedStepsAsync(Ct));

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Stopped, StopCode.StepFailed), (task.Status, task.StopCode));
        Assert.Contains("the worker died on all 3 attempts", task.StopReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Step_that_failed_with_errors_before_its_last_worker_died_says_so()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        for (var attempt = 1; attempt < Options.MaxAttempts; attempt++)
        {
            Assert.True(await Broker.FailAsync(await ClaimAsync($"w{attempt}"), $"w{attempt}", "codex AgentError: build failed", Ct));
        }

        // A wait for the limit between them overwrites the step's error but is not an attempt that failed.
        Assert.True(await Broker.DeferAsync(await ClaimAsync("wl"), "wl", "codex subscription limit: quota", Ct));
        await ExpireLeaseAsync((await ClaimAsync("w9")).StepRunId);
        Assert.Equal(1, await Engine.FailExhaustedStepsAsync(Ct));

        var task = await GetTaskAsync(id);
        Assert.Equal(StopCode.StepFailed, task.StopCode);
        Assert.Equal("refinement failed 2 of 3 attempts: codex AgentError: build failed; the worker died on the last one", task.StopReason);
    }

    [Theory]
    [InlineData("refinement", 3, 0, null, "refinement: the worker died on all 3 attempts")]
    [InlineData("implement", 3, 1, "timeout", "implement failed 1 of 3 attempts: timeout; the worker died on 2 of them")]
    public void Exhausted_message_comes_from_the_attempts(string step, int attempts, int failed, string? error, string expected) =>
        Assert.Equal(expected, TaskEngine.ExhaustedMessage(step, attempts, failed, error));

    [Fact]
    public async Task Refinement_that_refuses_the_task_stops_it_for_a_human_with_the_reason()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        await RunStepAsync(StepVerdict.Blocked, """{"summary":"s","questions":[],"blocked":"It asks to change src/Payments, which the project forbids."}""");

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.WaitingHuman, WaitingKind.Stop, StopCode.TaskBlocked), (task.Status, task.WaitingKind, task.StopCode));
        Assert.Equal("refinement refused the task: It asks to change src/Payments, which the project forbids.", task.StopReason);
    }

    [Fact]
    public void Only_stops_an_agent_asked_for_carry_its_reason()
    {
        var state = RouteState.New(TaskSource.Jira);
        var judge = new Decision.Stopped(new StopReason(StopCode.JudgeUndecided, "judge could not decide"), state);
        var human = new Decision.Stopped(new StopReason(StopCode.NeedsHuman, "implementation needs a human decision"), state);

        Assert.Same(judge, StepBroker.WithAgentReason(judge, """{"needs_human":"x"}"""));
        Assert.Equal("implementation needs a human decision: The task wants the endpoint open.",
            Assert.IsType<Decision.Stopped>(StepBroker.WithAgentReason(human, """{"needs_human":" The task wants the endpoint open. "}""")).Reason.Message);
        Assert.Same(human, StepBroker.WithAgentReason(human, """{"needs_human":null}"""));
    }

    [Fact]
    public async Task Waiting_tasks_free_their_slot_and_the_project_runs_at_most_its_limit()
    {
        var project = await ProjectAsync("orders-api", "tasks: { max_parallel: 2 }");
        var first = await TaskAsync(project, title: "first");
        var second = await TaskAsync(project, title: "second");
        var third = await TaskAsync(project, title: "third");

        Assert.Equal(2, await Engine.AdmitAllAsync(Ct));
        Assert.Equal(FactoryTaskStatus.Queued, (await GetTaskAsync(third)).Status);

        // The first task asks questions: it waits for a human and gives its slot to the third.
        var claim = await ClaimAsync();
        Assert.Equal(first, claim.TaskId);
        Assert.True(await Broker.CompleteAsync(claim, "w1", StepVerdict.Questions, """{"questions":[{"id":"q1","text":"Which API?"}]}""", Ct));

        var waiting = await GetTaskAsync(first);
        Assert.Equal((FactoryTaskStatus.WaitingHuman, WaitingKind.Answers, "planning"), (waiting.Status, waiting.WaitingKind, waiting.NextStep));
        Assert.Contains("Which API?", waiting.WaitingJson, StringComparison.Ordinal);
        Assert.NotNull(waiting.WaitingSince);
        Assert.Equal(FactoryTaskStatus.Running, (await GetTaskAsync(third)).Status);
        Assert.Equal(FactoryTaskStatus.Running, (await GetTaskAsync(second)).Status);
    }

    [Fact]
    public async Task Running_task_keeps_the_profile_version_it_was_admitted_with()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        var publishOff = Domain.Profiles.ProfileLoader.FromYaml("version: 1\nsteps: { publish: { enabled: false } }").Document!;
        await new Data.ProfileRepository(DataSource).AddVersionAsync(project, ProfileSource.Ui, publishOff.ToJsonString(), cancellationToken: Ct);

        await RunUntilIdleAsync(id);
        var next = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);
        await RunUntilIdleAsync(next);

        Assert.Equal((1, TaskOutcome.PrOpen), ((await GetTaskAsync(id)).ProfileVersion, (await GetTaskAsync(id)).Outcome));
        Assert.Equal((2, TaskOutcome.BranchReady), ((await GetTaskAsync(next)).ProfileVersion, (await GetTaskAsync(next)).Outcome));
    }

    [Fact]
    public async Task Custom_steps_and_their_executors_come_from_the_profile()
    {
        var project = await ProjectAsync("orders-api", """
            custom_steps:
              - { name: contract, after: implement, kind: agent, model: gpt-6.2-sol, prompt: Check the contract. }
              - { name: smoke, after: acceptance, kind: command, run: ./smoke.sh }
            """);
        var id = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        var path = await RunUntilIdleAsync(id);

        Assert.Equal([Refinement, Planning, Implement, Custom("contract"), WriteTests, Critic, Acceptance, Custom("smoke"), SecurityReview, ReleaseNotes, Publish], path);
        var runs = await StepRunsAsync(id);
        Assert.Equal((Executor.Codex, 1), runs.Where(r => r.Step == Custom("contract")).Select(r => (r.Executor, r.Round!.Value)).Single());
        Assert.Equal(Executor.Tool, runs.Single(r => r.Step == Custom("smoke")).Executor);
    }

    [Fact]
    public async Task Every_transition_is_in_the_journal_and_announced()
    {
        var project = await ProjectAsync("orders-api");
        var id = await TaskAsync(project);
        await using var listener = await DataSource.OpenConnectionAsync(Ct);
        var heard = new List<string>();
        listener.Notification += (_, e) => heard.Add(e.Payload);
        await using (var listen = new Npgsql.NpgsqlCommand($"LISTEN {Data.TaskRepository.EventsChannel}", listener))
        {
            await listen.ExecuteNonQueryAsync(Ct);
        }

        await Engine.AdmitAllAsync(Ct);
        await RunStepAsync(StepVerdict.NoQuestions);
        await listener.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        while (await listener.WaitAsync(TimeSpan.FromMilliseconds(200), Ct))
        {
        }

        var kinds = (await Tasks.ListEventsAsync(id, Ct)).Select(e => e.Kind).ToList();
        Assert.Equal(["created", "admitted", "step_enqueued", "step_claimed", "step_completed", "step_enqueued"], kinds);
        Assert.Equal(kinds.Count - 1, heard.Count);
        Assert.Contains(heard, p => p.Contains($"\"task_id\" : {id}", StringComparison.Ordinal) && p.Contains("step_completed", StringComparison.Ordinal));
    }

    private async Task ExpireLeaseAsync(long stepRunId) =>
        await ScalarAsync($"UPDATE step_runs SET lease_until = now() - interval '1 second' WHERE id = {stepRunId} RETURNING id");
}
