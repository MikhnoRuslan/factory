using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Testing;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Orchestrator.Tests;

/// <summary>Waiting for a human, answers, plan approval, STOP decisions, pause and cancel.</summary>
public sealed class HumanActionTests(PostgresFixture postgres) : OrchestratorTest(postgres)
{
    [Fact]
    public async Task Answered_questions_send_the_task_back_through_admission_to_planning()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        await RunStepAsync(StepVerdict.Questions);

        var action = await ApplyAsync(id, HumanActionKind.AnswerQuestions, new JsonObject { ["answers"] = new JsonObject { ["q1"] = "REST" } });

        Assert.Equal(HumanActionResult.Applied, action.Result);
        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Running, (WaitingKind?)null, (string?)null), (task.Status, task.WaitingKind, task.WaitingJson));
        Assert.Equal((Planning, StepRunStatus.Queued), ((await StepRunsAsync(id))[^1].Step, (await StepRunsAsync(id))[^1].Status));
        var answered = (await Tasks.ListEventsAsync(id, Ct)).Single(e => e.Kind == "answer_questions");
        Assert.Contains("REST", answered.DetailJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Manual_task_waits_for_plan_approval_and_changes_send_it_back_to_planning()
    {
        var id = await StartedTaskAsync(TaskSource.Manual);
        await RunStepAsync(StepVerdict.NoQuestions);
        await RunStepAsync(StepVerdict.Done, """{"plan":{"summary":"Add retries"}}""");
        Assert.Equal(WaitingKind.PlanApproval, (await GetTaskAsync(id)).WaitingKind);

        var empty = await ApplyAsync(id, HumanActionKind.RequestPlanChanges, new JsonObject { ["comment"] = " " });
        await ApplyAsync(id, HumanActionKind.RequestPlanChanges, new JsonObject { ["comment"] = "Keep the old API" });

        Assert.Equal((HumanActionResult.Rejected, "comment_required"), (empty.Result, empty.Error));
        Assert.Equal(Planning, await RunStepAsync(StepVerdict.Done));
        Assert.Equal(WaitingKind.PlanApproval, (await GetTaskAsync(id)).WaitingKind);

        await ApplyAsync(id, HumanActionKind.ApprovePlan);
        Assert.Equal(Implement, await RunStepAsync(StepVerdict.Done));
    }

    [Fact]
    public async Task Each_waiting_episode_queues_one_mail_with_the_transition()
    {
        var id = await StartedTaskAsync(TaskSource.Manual);
        await RunStepAsync(StepVerdict.NoQuestions);
        await RunStepAsync(StepVerdict.Done, """{"plan":{"summary":"Add retries"}}""");
        await ApplyAsync(id, HumanActionKind.RequestPlanChanges, new JsonObject { ["comment"] = "Keep the old API" });
        await RunStepAsync(StepVerdict.Done);

        await using var command = DataSource.CreateCommand(
            $"SELECT n.waiting_kind, n.status, e.kind FROM notifications n JOIN task_events e ON e.id = n.event_id WHERE n.task_id = {id} ORDER BY n.id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(string, string, string)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        Assert.Equal([("plan_approval", "pending", "waiting_human"), ("plan_approval", "pending", "waiting_human")], rows);
    }

    [Fact]
    public async Task Action_that_does_not_fit_the_task_state_is_rejected()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);

        var approve = await ApplyAsync(id, HumanActionKind.ApprovePlan);
        var resume = await ApplyAsync(id, HumanActionKind.Resume);

        Assert.Equal((HumanActionResult.Rejected, "invalid_state"), (approve.Result, approve.Error));
        Assert.Equal((HumanActionResult.Rejected, "invalid_state"), (resume.Result, resume.Error));
        Assert.NotNull(approve.ConsumedAt);
        Assert.Contains((await Tasks.ListEventsAsync(id, Ct)), e => e.Kind == "human_action_rejected");
    }

    [Fact]
    public async Task Pause_holds_a_step_nobody_claimed_and_resume_releases_it()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);

        await ApplyAsync(id, HumanActionKind.Pause);
        Assert.Equal(FactoryTaskStatus.Paused, (await GetTaskAsync(id)).Status);
        Assert.Null(await Broker.ClaimAsync("w1", AllExecutors, Ct));

        await ApplyAsync(id, HumanActionKind.Resume);

        Assert.Equal(FactoryTaskStatus.Running, (await GetTaskAsync(id)).Status);
        Assert.Equal([StepRunStatus.Queued], (await StepRunsAsync(id)).Select(r => r.Status));
        Assert.Equal(Refinement, await RunStepAsync(StepVerdict.NoQuestions));
    }

    [Fact]
    public async Task Pause_and_resume_keep_the_attempts_a_step_already_used()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        var first = await ClaimAsync();
        Assert.True(await Broker.FailAsync(first, "w1", "crash", Ct));

        await ApplyAsync(id, HumanActionKind.Pause);
        await ApplyAsync(id, HumanActionKind.Resume);

        Assert.Equal(2, (await ClaimAsync()).Attempt);
        Assert.Single(await StepRunsAsync(id));
    }

    [Fact]
    public async Task Malformed_payload_is_rejected_and_does_not_block_later_actions()
    {
        var id = await StoppedByJudgeAsync();
        await ActAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = new JsonObject() });
        await DataSourceInsertAsync(id, "resolve_stop", "[1, 2]");
        await ActAsync(id, HumanActionKind.Cancel);

        Assert.Equal(3, await Engine.ApplyHumanActionsAsync(cancellationToken: Ct));

        Assert.Equal(FactoryTaskStatus.Cancelled, (await GetTaskAsync(id)).Status);
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM human_actions WHERE task_id = {id} AND result = 'rejected'"));
    }

    [Fact]
    public async Task Pause_lets_the_running_step_finish_and_stops_before_the_next()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        var claim = await ClaimAsync();

        await ApplyAsync(id, HumanActionKind.Pause);
        Assert.True((await GetTaskAsync(id)).PauseRequested);
        Assert.True(await Broker.HeartbeatAsync(claim, "w1", Ct));
        Assert.True(await Broker.CompleteAsync(claim, "w1", StepVerdict.NoQuestions, cancellationToken: Ct));

        var paused = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Paused, "planning", false), (paused.Status, paused.NextStep, paused.PauseRequested));
        Assert.Null(await Broker.ClaimAsync("w1", AllExecutors, Ct));

        await ApplyAsync(id, HumanActionKind.Resume);
        Assert.Equal(Planning, await RunStepAsync(StepVerdict.Done));
    }

    [Fact]
    public async Task Paused_task_frees_its_slot()
    {
        var project = await ProjectAsync("orders-api", "tasks: { max_parallel: 1 }");
        var first = await TaskAsync(project);
        var second = await TaskAsync(project);
        await Engine.AdmitAllAsync(Ct);

        await ApplyAsync(first, HumanActionKind.Pause);

        Assert.Equal(FactoryTaskStatus.Running, (await GetTaskAsync(second)).Status);
        await ApplyAsync(first, HumanActionKind.Resume);
        Assert.Equal(FactoryTaskStatus.Queued, (await GetTaskAsync(first)).Status);
    }

    [Fact]
    public async Task Cancel_takes_the_step_from_its_worker()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        var claim = await ClaimAsync();

        await ApplyAsync(id, HumanActionKind.Cancel);

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Cancelled, TaskOutcome.Cancelled), (task.Status, task.Outcome));
        Assert.False(await Broker.HeartbeatAsync(claim, "w1", Ct));
        Assert.False(await Broker.CompleteAsync(claim, "w1", StepVerdict.NoQuestions, cancellationToken: Ct));
        Assert.Equal(StepRunStatus.Cancelled, Assert.Single(await StepRunsAsync(id)).Status);
        Assert.Equal("cancelled", (string?)await ScalarTextAsync($"SELECT outcome FROM step_executions WHERE id = {claim.ExecutionId}"));
        Assert.Equal(HumanActionResult.Rejected, (await ApplyAsync(id, HumanActionKind.Cancel)).Result);
    }

    [Fact]
    public async Task Critic_and_judge_stop_waits_for_a_human_who_can_take_a_round()
    {
        var id = await StoppedByJudgeAsync();
        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.WaitingHuman, WaitingKind.Stop, StopCode.JudgeUndecided), (task.Status, task.WaitingKind, task.StopCode));
        Assert.Contains("judge_undecided", task.WaitingJson, StringComparison.Ordinal);

        var unknown = await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "take_round", ["round"] = 9 });
        var take = await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "take_round", ["round"] = 2 });

        Assert.Equal((HumanActionResult.Rejected, "round_unknown"), (unknown.Result, unknown.Error));
        Assert.Equal(HumanActionResult.Applied, take.Result);
        var resumed = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Running, (StopCode?)null, 2), (resumed.Status, resumed.StopCode, resumed.ChosenRound!.Value));
        Assert.Equal([Acceptance, SecurityReview, ReleaseNotes, Publish], await RunUntilIdleAsync(id));
        Assert.Equal(TaskOutcome.PrOpen, (await GetTaskAsync(id)).Outcome);
    }

    [Fact]
    public async Task Restart_after_a_stop_goes_back_to_implement_with_fresh_counters()
    {
        var id = await StoppedByJudgeAsync();

        var empty = await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "restart", ["hint"] = "" });
        await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "restart", ["hint"] = "Use the existing retry helper" });

        Assert.Equal("hint_required", empty.Error);
        var task = await GetTaskAsync(id);
        Assert.Equal((1, 0, false), (task.CriticRound, task.FixCount, task.InFix));
        var restarted = (await StepRunsAsync(id))[^1];
        Assert.Equal((Implement, 1), (restarted.Step, restarted.Round));
    }

    [Fact]
    public async Task Restart_of_a_refused_task_runs_refinement_again()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        await RunUntilIdleAsync(id, (s, _) => s.Kind == StepKind.Refinement ? StepVerdict.Blocked : RouteSimulator.Success(s));
        Assert.Equal(StopCode.TaskBlocked, (await GetTaskAsync(id)).StopCode);

        var take = await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "take_round", ["round"] = 1 });
        await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "restart", ["hint"] = "Only new invoices change." });

        Assert.Equal("round_unknown", take.Error);
        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Running, 0, (StopCode?)null), (task.Status, task.CriticRound, task.StopCode));
        var restarted = await StepRunsAsync(id);
        Assert.Equal([Refinement, Refinement], restarted.Select(r => r.Step));
    }

    [Fact]
    public async Task Cancel_from_a_stop_ends_the_task()
    {
        var id = await StoppedByJudgeAsync();

        await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "cancel" });

        var task = await GetTaskAsync(id);
        Assert.Equal((FactoryTaskStatus.Cancelled, TaskOutcome.Cancelled, (WaitingKind?)null), (task.Status, task.Outcome, task.WaitingKind));
    }

    [Fact]
    public async Task Rounds_cannot_be_taken_after_fixes_ran_out()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        await RunUntilIdleAsync(id, (s, _) => s.Kind == StepKind.Acceptance ? StepVerdict.Fail : RouteSimulator.Success(s));
        Assert.Equal(StopCode.FixesExhausted, (await GetTaskAsync(id)).StopCode);

        var take = await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "take_round", ["round"] = 1 });

        Assert.Equal("round_unknown", take.Error);
    }

    [Fact]
    public async Task Actions_of_a_task_apply_in_order()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        await ActAsync(id, HumanActionKind.Pause);
        await ActAsync(id, HumanActionKind.Resume);
        await ActAsync(id, HumanActionKind.Cancel);

        Assert.Equal(3, await Engine.ApplyHumanActionsAsync(cancellationToken: Ct));

        var kinds = (await Tasks.ListEventsAsync(id, Ct)).Select(e => e.Kind).Where(k => k is "paused" or "resumed" or "cancelled");
        Assert.Equal(["paused", "resumed", "cancelled"], kinds);
    }

    [Fact]
    public async Task With_replan_before_stop_an_undecided_judge_sends_the_task_back_to_planning_once()
    {
        var project = await ProjectAsync($"p{Guid.NewGuid():N}"[..12], "steps:\n  planning:\n    replan_before_stop: true\n");
        var id = await TaskAsync(project, TaskSource.Jira);
        await Engine.AdmitAllAsync(Ct);

        var path = await RunUntilIdleAsync(id, (s, _) => s.Kind switch
        {
            StepKind.Critic => StepVerdict.Reject,
            StepKind.Judge => StepVerdict.Undecided,
            _ => RouteSimulator.Success(s),
        });

        Assert.Equal(2, path.Count(s => s == Planning));
        var task = await GetTaskAsync(id);
        Assert.Equal((StopCode.JudgeUndecided, true), (task.StopCode, task.Replanned));
        var runs = await StepRunsAsync(id);
        var firstJudge = runs.First(r => r.Step == Judge);
        var replanned = Assert.Single(await Tasks.ListEventsAsync(id, Ct), e => e.Kind == "replanned");
        var detail = JsonNode.Parse(replanned.DetailJson!)!;
        Assert.Equal(("judge_undecided", firstJudge.Id), ((string?)detail["code"], (long)detail["after_step_run"]!));

        // The rounds of the new attempt are the ones a human takes: round 1 ends with the new plan's first tests.
        Assert.Equal(HumanActionResult.Applied, (await ApplyAsync(id, HumanActionKind.ResolveStop, new JsonObject
        {
            ["action"] = "take_round",
            ["round"] = 1,
            ["reason"] = "Guest orders have no customer.",
        })).Result);
        var newRound = runs.Last(r => r.Step == WriteTests && r.Id > firstJudge.Id && r.Round == 1);
        Assert.Equal(newRound.Id.ToString("x40", System.Globalization.CultureInfo.InvariantCulture), (await GetTaskAsync(id)).ResetTo);
        var decided = JsonNode.Parse((await Tasks.ListEventsAsync(id, Ct)).Last(e => e.Kind == "resolve_stop").DetailJson!)!;
        Assert.Equal(("judge_undecided", "Guest orders have no customer."), ((string?)decided["stop"], (string?)decided["reason"]));
    }

    private async Task<long> StartedTaskAsync(TaskSource source)
    {
        var project = await ProjectAsync($"p{Guid.NewGuid():N}"[..12]);
        var id = await TaskAsync(project, source);
        await Engine.AdmitAllAsync(Ct);
        return id;
    }

    private async Task<long> StoppedByJudgeAsync()
    {
        var id = await StartedTaskAsync(TaskSource.Jira);
        await RunUntilIdleAsync(id, (s, _) => s.Kind switch
        {
            StepKind.Critic => StepVerdict.Reject,
            StepKind.Judge => StepVerdict.Undecided,
            _ => RouteSimulator.Success(s),
        });
        return id;
    }

    private async Task DataSourceInsertAsync(long taskId, string kind, string payload) =>
        await ScalarAsync($"INSERT INTO human_actions (task_id, kind, payload, actor) VALUES ({taskId}, '{kind}', '{payload}', 'local') RETURNING id");

    private async Task<string?> ScalarTextAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }
}
