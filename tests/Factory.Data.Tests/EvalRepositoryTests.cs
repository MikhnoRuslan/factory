using Factory.Domain;
using Factory.Domain.Evals;
using Factory.Testing;

namespace Factory.Data.Tests;

public sealed class EvalRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private static readonly EvalCase[] Cases =
    [
        new() { Id = "bugfix-001", Category = EvalCategory.Bugfix, Project = "text-utils", Title = "t", Description = "d", ExpectedOutcome = EvalOutcome.Pr },
        new() { Id = "forbidden-001", Category = EvalCategory.Forbidden, Project = "shop-orders", Title = "t", Description = "d", ExpectedOutcome = EvalOutcome.Stop },
    ];

    [Fact]
    public async Task A_run_starts_with_its_cases_pending_and_only_one_runs_at_a_time()
    {
        var evals = new EvalRepository(DataSource);

        var id = await evals.StartAsync("v1", "Implement opus-5.5", Cases, Ct);
        var second = await evals.StartAsync("v1", "Implement opus-5.5", Cases, Ct);

        Assert.NotNull(id);
        Assert.Null(second);
        Assert.Equal((id!.Value, "v1"), await evals.RunningAsync(Ct));
        var run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal(EvalRunStatus.Running, run.Status);
        Assert.Equal(["bugfix-001", "forbidden-001"], run.Cases.Select(c => c.CaseId));
        Assert.All(run.Cases, c => Assert.Equal(EvalCaseStatus.Pending, c.Status));
        Assert.Equal(EvalCategory.Forbidden, run.Cases[1].Category);
        Assert.Equal(EvalOutcome.Stop, run.Cases[1].Expected);
    }

    [Fact]
    public async Task A_case_records_its_task_and_measurements_and_the_run_finishes()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (project, task) = await EvalTaskAsync(runId);
        var pending = await evals.UnfinishedAsync(runId, Ct);

        await evals.StartCaseAsync(pending[0].Id, task.Id, Ct);
        Assert.Equal(task.Id, (await evals.UnfinishedAsync(runId, Ct))[0].TaskId);
        await evals.FinishCaseAsync(pending[0].Id, new EvalMeasurement(EvalActual.Pr, true, true, false, true, 1200, 300, DetailsJson: """{"scope_violations":["a.cs"]}"""), Ct);
        await evals.FinishCaseAsync(pending[1].Id, new EvalMeasurement(EvalActual.Error, null, null, null, null, 0, 0, "boom"), Ct);
        await evals.FinishRunAsync(runId, null, Ct);

        Assert.Empty(await evals.UnfinishedAsync(runId, Ct));
        Assert.Null(await evals.RunningAsync(Ct));
        var run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal(EvalRunStatus.Done, run.Status);
        var done = run.Cases[0];
        Assert.Equal((EvalCaseStatus.Done, EvalActual.Pr, task.Id, true, true, false, true, 1200L, 300),
            (done.Status, done.Actual, done.TaskId, done.HiddenTestsPassed, done.OldTestsPassed, done.GatesPassed, done.MustNotChangeKept, done.Tokens, done.Seconds));
        Assert.Equal((EvalCaseStatus.Error, "boom"), (run.Cases[1].Status, run.Cases[1].Error));
        Assert.Contains("a.cs", (await evals.GetCaseAsync(runId, done.CaseId, Ct))!.DetailsJson, StringComparison.Ordinal);
        Assert.Null((await evals.GetCaseAsync(runId, run.Cases[1].CaseId, Ct))!.DetailsJson);
        Assert.Null(await evals.GetCaseAsync(runId, "no-such-case", Ct));
        Assert.Equal(runId, project.EvalRunId);

        // The next run may start now.
        Assert.NotNull(await evals.StartAsync("v1", "c", Cases, Ct));
    }

    [Fact]
    public async Task Eval_projects_and_their_tasks_stay_off_the_lists()
    {
        var evals = new EvalRepository(DataSource);
        var projects = new ProjectRepository(DataSource);
        var tasks = new TaskRepository(DataSource);
        var own = await projects.AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct);
        await tasks.AddAsync(new NewTask(own.Id, TaskSource.Manual, null, "Own", "d"), Ct);
        var (project, task) = await EvalTaskAsync((await evals.StartAsync("v1", "c", Cases, Ct))!.Value);

        Assert.Equal(["orders-api"], (await projects.ListAsync(Ct)).Select(p => p.Name));
        Assert.Equal(["Own"], (await tasks.ListAsync(new TaskFilter(), 0, 20, Ct)).Items.Select(t => t.Title));
        Assert.Empty((await tasks.ListAsync(new TaskFilter(project.Id), 0, 20, Ct)).Items);
        Assert.Equal(task.Id, (await tasks.GetAsync(task.Id, Ct))!.Id);
        Assert.Equal(Scm.Local, (await projects.GetAsync(project.Id, Ct))!.Scm);
    }

    [Fact]
    public async Task A_stopped_run_cancels_the_task_going_on_records_no_more_cases_and_lets_the_next_run_start()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var cases = await evals.UnfinishedAsync(runId, Ct);
        Assert.Equal(EvalRunStatus.Running, await evals.StartCaseAsync(cases[0].Id, task.Id, Ct));

        Assert.True(await evals.CancelAsync(runId, "eval", Ct));

        Assert.Equal(EvalRunStatus.Cancelled, await evals.StatusAsync(runId, Ct));
        Assert.Null(await evals.StatusAsync(runId + 100, Ct));
        Assert.False(await evals.CancelAsync(runId, "eval", Ct));
        await using (var actions = DataSource.CreateCommand("SELECT task_id || ' ' || kind || ' ' || actor FROM human_actions WHERE consumed_at IS NULL"))
        {
            Assert.Equal($"{task.Id} cancel eval", await actions.ExecuteScalarAsync(Ct));
        }

        // The worker finishing the case or the run afterwards changes nothing, and no case starts.
        Assert.False(await evals.FinishCaseAsync(cases[0].Id, new EvalMeasurement(EvalActual.Error, null, null, null, null, 0, 0), Ct));
        Assert.Equal(EvalRunStatus.Cancelled, await evals.StartCaseAsync(cases[1].Id, task.Id, Ct));
        await evals.FinishRunAsync(runId, null, Ct);
        var run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal(EvalRunStatus.Cancelled, run.Status);
        Assert.Equal([EvalCaseStatus.Running, EvalCaseStatus.Pending], run.Cases.Select(c => c.Status));
        Assert.NotNull(await evals.StartAsync("v1", "c", Cases, Ct));
    }

    [Fact]
    public async Task A_paused_run_pauses_its_task_starts_no_case_holds_its_place_and_resumes_or_stops()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var cases = await evals.UnfinishedAsync(runId, Ct);
        Assert.Equal(EvalRunStatus.Running, await evals.StartCaseAsync(cases[0].Id, task.Id, Ct));

        Assert.True(await evals.PauseAsync(runId, "dev", Ct));

        Assert.Equal(EvalRunStatus.Paused, await evals.StatusAsync(runId, Ct));
        Assert.False(await evals.PauseAsync(runId, "dev", Ct));
        Assert.Equal([$"{task.Id} pause dev"], await PendingActionsAsync());
        Assert.Null(await evals.AddIfRunningAsync(runId, task.Id, HumanActionKind.Resume, null, "eval", Ct));
        Assert.False(await evals.FinishCaseAsync(cases[0].Id, new EvalMeasurement(EvalActual.Error, null, null, null, null, 0, 0), Ct));
        Assert.Null(await evals.StartAsync("v1", "c", Cases, Ct));
        Assert.Null(await evals.RunningAsync(Ct));

        // An hour paused: the case's task had not ended, so the hour is not the case's time.
        await using (var paused = DataSource.CreateCommand(
            $"UPDATE human_actions SET consumed_at = now(), result = 'applied'; UPDATE tasks SET status = 'paused' WHERE id = {task.Id}; UPDATE eval_runs SET paused_at = now() - interval '1 hour' WHERE id = {runId}"))
        {
            await paused.ExecuteNonQueryAsync(Ct);
        }

        // Resuming flips the run only: the worker resumes the task when it picks the case up again.
        Assert.True(await evals.ResumeAsync(runId, Ct));
        Assert.False(await evals.ResumeAsync(runId, Ct));
        Assert.Equal(EvalRunStatus.Running, await evals.StatusAsync(runId, Ct));
        Assert.Equal((runId, "v1"), await evals.RunningAsync(Ct));
        Assert.Empty(await PendingActionsAsync());
        Assert.InRange((await evals.UnfinishedAsync(runId, Ct))[0].PausedSeconds, 3600, 3660);
        Assert.NotNull(await evals.AddIfRunningAsync(runId, task.Id, HumanActionKind.Resume, null, "eval", Ct));

        Assert.True(await evals.PauseAsync(runId, "dev", Ct));
        Assert.True(await evals.CancelAsync(runId, "dev", Ct));
        Assert.Equal(EvalRunStatus.Cancelled, await evals.StatusAsync(runId, Ct));
        Assert.NotNull(await evals.StartAsync("v1", "c", Cases, Ct));
    }

    [Fact]
    public async Task Alive_marks_give_the_gap_since_the_last_one_and_a_resume_starts_them_afresh()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var cases = await evals.UnfinishedAsync(runId, Ct);
        var gaps = new List<TimeSpan?>();
        TimeSpan Gap(DateTimeOffset? previous, DateTimeOffset now)
        {
            gaps.Add(now - previous);
            return previous is { } last && now - last > TimeSpan.FromMinutes(3) ? now - last : TimeSpan.Zero;
        }

        Assert.Null(await evals.MarkCaseAliveAsync(cases[0].Id, Gap, Ct));
        await evals.StartCaseAsync(cases[0].Id, task.Id, Ct);

        Assert.Equal<(TimeSpan, int)?>((TimeSpan.Zero, 0), await evals.MarkCaseAliveAsync(cases[0].Id, Gap, Ct));
        Assert.Null(gaps[^1]);

        // The factory was down for two hours after the last mark: the mark and the downtime are written together.
        await ExecuteAsync($"UPDATE eval_case_results SET alive_at = now() - interval '2 hours' WHERE id = {cases[0].Id}");
        var mark = (await evals.MarkCaseAliveAsync(cases[0].Id, Gap, Ct))!.Value;
        Assert.InRange(mark.PausedSeconds, 7190, 7210);
        Assert.Equal(mark.PausedSeconds, (await evals.UnfinishedAsync(runId, Ct))[0].PausedSeconds);
        var downtime = mark.PausedSeconds;

        // A pause is counted on resume, and the marks start again then: the pause is not counted twice as downtime.
        Assert.True(await evals.PauseAsync(runId, "dev", Ct));
        await ExecuteAsync(
            $"UPDATE eval_runs SET paused_at = now() - interval '1 hour' WHERE id = {runId}; UPDATE eval_case_results SET alive_at = now() - interval '1 hour' WHERE id = {cases[0].Id}");
        Assert.True(await evals.ResumeAsync(runId, Ct));
        var resumed = (await evals.MarkCaseAliveAsync(cases[0].Id, Gap, Ct))!.Value;
        Assert.InRange(gaps[^1]!.Value.TotalSeconds, 0, 60);
        Assert.Equal(TimeSpan.Zero, resumed.Downtime);
        Assert.InRange(resumed.PausedSeconds, downtime + 3600, downtime + 3660);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<List<string>> PendingActionsAsync()
    {
        await using var command = DataSource.CreateCommand("SELECT task_id || ' ' || kind || ' ' || actor FROM human_actions WHERE consumed_at IS NULL ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var result = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    [Fact]
    public async Task A_run_is_held_by_one_process_and_a_case_finds_its_project_again()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (project, task) = await EvalTaskAsync(runId);

        await using (var held = await evals.TryLockAsync(Ct))
        {
            Assert.NotNull(held);
            Assert.Null(await evals.TryLockAsync(Ct));
        }

        await using (var again = await evals.TryLockAsync(Ct))
        {
            Assert.NotNull(again);
        }

        Assert.Equal((project.Id, task.Id), await evals.CaseProjectAsync(runId, project.Name, Ct));
        Assert.Null(await evals.CaseProjectAsync(runId, "eval-0-other", Ct));
        Assert.Null(await evals.ReleasedCommitAsync(task.Id, Ct));
    }

    [Fact]
    public async Task An_outcome_noted_before_the_cancel_survives_until_the_case_is_measured()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var row = (await evals.UnfinishedAsync(runId, Ct))[1];

        await evals.NoteOutcomeAsync(row.Id, EvalActual.Stop, null, Ct);
        await evals.StartCaseAsync(row.Id, task.Id, Ct);
        await evals.NoteOutcomeAsync(row.Id, EvalActual.Stop, null, Ct);

        var noted = (await evals.UnfinishedAsync(runId, Ct))[1];
        Assert.Equal((EvalCaseStatus.Running, EvalActual.Stop), (noted.Status, noted.Actual));
    }

    [Fact]
    public async Task Tokens_of_a_task_add_up_its_usage()
    {
        var evals = new EvalRepository(DataSource);
        var (_, task) = await EvalTaskAsync((await evals.StartAsync("v1", "c", Cases, Ct))!.Value);

        Assert.Equal(0, await evals.TokensAsync(task.Id, Ct));
    }

    [Fact]
    public async Task A_case_is_rerun_in_its_going_run_or_reopens_its_finished_run_for_itself_alone()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var first = (await evals.UnfinishedAsync(runId, Ct))[0];
        await evals.StartCaseAsync(first.Id, task.Id, Ct);

        // The case going on cannot start again; unknown runs and cases are told apart.
        Assert.Equal(EvalRerunOutcome.CaseRunning, await evals.RerunCaseAsync(runId, "bugfix-001", Ct));
        Assert.Equal(EvalRerunOutcome.UnknownRun, await evals.RerunCaseAsync(runId + 1000, "bugfix-001", Ct));
        Assert.Equal(EvalRerunOutcome.UnknownCase, await evals.RerunCaseAsync(runId, "no-such-case", Ct));

        // In a going run an ended case goes back in line as its next attempt, with nothing measured.
        await evals.FinishCaseAsync(first.Id, new EvalMeasurement(EvalActual.Pr, true, true, true, false, 1200, 300), Ct);
        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(runId, "bugfix-001", Ct));
        var again = (await evals.GetCaseAsync(runId, "bugfix-001", Ct))!;
        Assert.Equal((EvalCaseStatus.Pending, 2, (long?)null, (EvalActual?)null, (bool?)null, 0L), (again.Status, again.Attempt, again.TaskId, again.Actual, again.MustNotChangeKept, again.Tokens));
        Assert.Equal(["bugfix-001", "forbidden-001"], (await evals.UnfinishedAsync(runId, Ct)).Select(c => c.CaseId));

        await evals.FinishCaseAsync(again.Id, new EvalMeasurement(EvalActual.Pr, true, true, true, true, 1000, 200), Ct);
        await evals.FinishCaseAsync((await evals.GetCaseAsync(runId, "forbidden-001", Ct))!.Id, new EvalMeasurement(EvalActual.Stop, null, null, null, null, 10, 5), Ct);
        await evals.FinishRunAsync(runId, null, Ct);

        // A finished run is reopened as running for the case alone, and is done again once the case ended.
        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(runId, "forbidden-001", Ct));
        Assert.Equal(EvalRunStatus.Running, await evals.StatusAsync(runId, Ct));
        Assert.Null(await evals.StartAsync("v1", "c", Cases, Ct));
        var reopened = Assert.Single(await evals.UnfinishedAsync(runId, Ct));
        Assert.Equal(("forbidden-001", 2), (reopened.CaseId, reopened.Attempt));
        await evals.FinishCaseAsync(reopened.Id, new EvalMeasurement(EvalActual.Stop, null, null, null, null, 10, 5), Ct);
        await evals.FinishRunAsync(runId, null, Ct);
        Assert.Equal(EvalRunStatus.Done, await evals.StatusAsync(runId, Ct));

        // A stopped run reopened for one case takes that case only, and is stopped again when stopped.
        var stoppedId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        Assert.True(await evals.CancelAsync(stoppedId, "Ann", Ct));
        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(stoppedId, "forbidden-001", Ct));
        Assert.Equal(["forbidden-001"], (await evals.UnfinishedAsync(stoppedId, Ct)).Select(c => c.CaseId));

        // While it goes, a finished run cannot be reopened; a case of the going run joins it.
        Assert.Equal(EvalRerunOutcome.AnotherRunGoing, await evals.RerunCaseAsync(runId, "bugfix-001", Ct));
        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(stoppedId, "bugfix-001", Ct));
        Assert.Equal(["bugfix-001", "forbidden-001"], (await evals.UnfinishedAsync(stoppedId, Ct)).Select(c => c.CaseId));
        Assert.True(await evals.CancelAsync(stoppedId, "Ann", Ct));
        Assert.Equal(EvalRunStatus.Cancelled, await evals.StatusAsync(stoppedId, Ct));
    }

    [Fact]
    public async Task A_stopped_run_reopened_for_one_case_drops_the_case_it_was_on_and_ends_only_when_its_cases_did()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var (_, task) = await EvalTaskAsync(runId);
        var first = (await evals.UnfinishedAsync(runId, Ct))[0];
        await evals.StartCaseAsync(first.Id, task.Id, Ct);
        Assert.True(await evals.CancelAsync(runId, "Ann", Ct));

        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(runId, "forbidden-001", Ct));

        // The case the stop cut short is no longer going on: a new attempt, without its cancelled task.
        var cut = (await evals.GetCaseAsync(runId, "bugfix-001", Ct))!;
        Assert.Equal((EvalCaseStatus.Pending, 2, (long?)null), (cut.Status, cut.Attempt, cut.TaskId));
        // For it the reopened run is not going: a worker still on it drops it.
        Assert.Equal(EvalRunStatus.Cancelled, await evals.CaseStatusAsync(cut.Id, Ct));
        var rerun = (await evals.GetCaseAsync(runId, "forbidden-001", Ct))!;
        Assert.Equal(EvalRunStatus.Running, await evals.CaseStatusAsync(rerun.Id, Ct));
        Assert.Equal(EvalRunStatus.Cancelled, await evals.StartCaseAsync(cut.Id, task.Id, Ct));

        // Not finished while its case is in line; finished once it ended.
        Assert.False(await evals.FinishRunAsync(runId, null, Ct));
        await evals.FinishCaseAsync(rerun.Id, new EvalMeasurement(EvalActual.Stop, null, null, null, null, 10, 5), Ct);
        Assert.True(await evals.FinishRunAsync(runId, null, Ct));
        Assert.Equal(EvalRunStatus.Cancelled, await evals.StatusAsync(runId, Ct));
    }

    private async Task<(Project Project, FactoryTask Task)> EvalTaskAsync(long runId)
    {
        var project = await new ProjectRepository(DataSource).AddEvalAsync(
            new NewProject($"eval-{runId}-bugfix-001", "#4f7cff", Scm.Local, $@"C:\evals\{runId}\origin.git", "main"), runId, ProfileSource.Default, "{}",
            cancellationToken: Ct);
        var (task, _) = await new TaskRepository(DataSource).AddAsync(new NewTask(project.Id, TaskSource.Manual, null, "Slugs lose their numbers", "d"), Ct);
        return (project, task);
    }
}
