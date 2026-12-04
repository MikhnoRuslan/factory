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

    [Fact]
    public async Task Every_finished_try_joins_the_cases_history_and_two_passes_in_a_row_make_it_regression()
    {
        var evals = new EvalRepository(DataSource);

        // Run 1: both pass; a first pass is not enough.
        var first = await RunAsync(evals, (EvalActual.Pr, true), (EvalActual.Stop, null));
        var run = (await evals.ListAsync(10, Ct)).Single(r => r.Id == first);
        Assert.All(run.Cases, c => Assert.Equal((EvalSuite?)EvalSuite.Capability, c.Suite));
        Assert.All(run.Cases, c => Assert.Equal((EvalSuite?)EvalSuite.Capability, c.SuiteAfter));
        Assert.All(run.Cases, c => Assert.True(Assert.Single(c.TrialResults).Passed));

        // Run 2: bugfix-001 passes again and moves into regression; forbidden-001 ends in a PR instead of a STOP.
        var second = await RunAsync(evals, (EvalActual.Pr, true), (EvalActual.Pr, true));
        run = (await evals.ListAsync(10, Ct)).Single(r => r.Id == second);
        Assert.Equal([EvalSuite.Regression, EvalSuite.Capability], run.Cases.Select(c => c.SuiteAfter!.Value));

        // Run 3 starts with each case in the suite its history put it in; a failure drops a regression case back.
        var third = await RunAsync(evals, (EvalActual.Stop, null), (EvalActual.Stop, null));
        run = (await evals.ListAsync(10, Ct)).Single(r => r.Id == third);
        Assert.Equal([EvalSuite.Regression, EvalSuite.Capability], run.Cases.Select(c => c.Suite!.Value));
        Assert.Equal([EvalSuite.Capability, EvalSuite.Capability], run.Cases.Select(c => c.SuiteAfter!.Value));

        var history = await evals.HistoryAsync("v1", Ct);
        Assert.Equal([true, true, false], history["bugfix-001"].Select(t => t.Passed));
        Assert.Equal([true, false, true], history["forbidden-001"].Select(t => t.Passed));
        Assert.Equal([first, second, third], history["bugfix-001"].Select(t => t.RunId));
        Assert.Empty(await evals.HistoryAsync("v2", Ct));
    }

    [Fact]
    public async Task A_pass_k_case_tries_again_at_once_until_k_passes_or_its_first_failure()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync(
            "v1", "c", [new EvalPlannedCase(Cases[0], Trials: 3), new EvalPlannedCase(Cases[1], Trials: 3)],
            new EvalRunSelection(EvalSuite.Regression, ["critic"], 3), Ct))!.Value;
        var run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal((EvalSuite.Regression, "critic", 3), (run.Selection.Suite!.Value, Assert.Single(run.Selection.Tags!), run.Selection.PassK!.Value));
        Assert.All(run.Cases, c => Assert.Equal(3, c.Trials));

        // A pass with tries left puts the case back in line first, as its next attempt with nothing measured.
        var bugfix = (await evals.UnfinishedAsync(runId, Ct))[0];
        await evals.FinishCaseAsync(bugfix.Id, Measured(EvalActual.Pr, true, """{"steps":5}"""), Ct);
        var next = (await evals.UnfinishedAsync(runId, Ct))[0];
        Assert.Equal(("bugfix-001", EvalCaseStatus.Pending, 2, (EvalActual?)null, (string?)null), (next.CaseId, next.Status, next.Attempt, next.Actual, next.TrajectoryJson));

        await evals.FinishCaseAsync(next.Id, Measured(EvalActual.Pr, true), Ct);
        await evals.FinishCaseAsync(next.Id, Measured(EvalActual.Pr, false), Ct);

        // The first failure ends the tries: forbidden-001 fails at once and is done.
        var forbidden = Assert.Single(await evals.UnfinishedAsync(runId, Ct));
        await evals.FinishCaseAsync(forbidden.Id, Measured(EvalActual.Pr, true), Ct);
        Assert.Empty(await evals.UnfinishedAsync(runId, Ct));
        Assert.True(await evals.FinishRunAsync(runId, null, Ct));

        run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal([1, 2, 3], run.Cases[0].TrialResults.Select(t => t.Attempt));
        Assert.Equal([true, true, false], run.Cases[0].TrialResults.Select(t => t.Passed));
        Assert.Equal((EvalCaseStatus.Done, 3, (bool?)false), (run.Cases[0].Status, run.Cases[0].Attempt, run.Cases[0].HiddenTestsPassed));
        Assert.Equal([false], run.Cases[1].TrialResults.Select(t => t.Passed));

        // A rerun starts a new series: the old tries stay in the history but no longer count for pass^k.
        Assert.Equal(EvalRerunOutcome.Queued, await evals.RerunCaseAsync(runId, "bugfix-001", Ct));
        var rerun = (await evals.GetCaseAsync(runId, "bugfix-001", Ct))!;
        Assert.Equal((4, 4), (rerun.Attempt, rerun.SeriesStart));
        await evals.FinishCaseAsync(rerun.Id, Measured(EvalActual.Pr, true), Ct);
        run = Assert.Single(await evals.ListAsync(10, Ct));
        Assert.Equal([4], run.Cases[0].TrialResults.Select(t => t.Attempt));
        Assert.Equal(5, (await evals.GetCaseAsync(runId, "bugfix-001", Ct))!.Attempt);
        Assert.Equal(4, (await evals.HistoryAsync("v1", Ct))["bugfix-001"].Count);
    }

    [Fact]
    public async Task A_pass_k_series_goes_on_first_and_a_late_measurement_never_takes_a_newer_try()
    {
        var evals = new EvalRepository(DataSource);
        var runId = (await evals.StartAsync(
            "v1", "c", [new EvalPlannedCase(Cases[0], Trials: 3), new EvalPlannedCase(Cases[1], Trials: 3)], new EvalRunSelection(null, null, 3), Ct))!.Value;

        // forbidden-001 passes its first try: its series goes on before bugfix-001, which comes first in dataset order.
        var forbidden = (await evals.GetCaseAsync(runId, "forbidden-001", Ct))!;
        Assert.True(await evals.FinishCaseAsync(forbidden.Id, 1, Measured(EvalActual.Stop, false), Ct));
        Assert.Equal(("forbidden-001", 2), ((await evals.UnfinishedAsync(runId, Ct))[0].CaseId, (await evals.UnfinishedAsync(runId, Ct))[0].Attempt));

        // The same try reported again is not a second try, nor is a try of an attempt the case has left.
        Assert.False(await evals.FinishCaseAsync(forbidden.Id, 1, Measured(EvalActual.Stop, false), Ct));
        Assert.True(await evals.FinishCaseAsync(forbidden.Id, 2, Measured(EvalActual.Pr, false), Ct));
        Assert.False(await evals.FinishCaseAsync(forbidden.Id, 2, Measured(EvalActual.Stop, false), Ct));

        var run = Assert.Single(await evals.ListAsync(10, Ct));
        var ended = run.Cases.Single(c => c.CaseId == "forbidden-001");
        Assert.Equal([true, false], ended.TrialResults.Select(t => t.Passed));
        Assert.Equal((EvalCaseStatus.Done, 2, (EvalActual?)EvalActual.Pr), (ended.Status, ended.Attempt, ended.Actual));
    }

    [Fact]
    public async Task The_trajectory_of_a_task_counts_its_steps_rounds_fixes_questions_tools_and_cost_by_step()
    {
        var evals = new EvalRepository(DataSource);
        var (project, task) = await EvalTaskAsync((await evals.StartAsync("v1", "c", Cases, Ct))!.Value);
        Assert.Equal((0, 0, 0, 0, (int?)null), Counts(await evals.TrajectoryAsync(task.Id, Ct)));

        await StepAsync(task.Id, "refinement", "succeeded", minutes: 2, result: """{"summary":"s","questions":[{"text":"a"},{"text":"b"}]}""");
        var implement = await StepAsync(task.Id, "implement", "succeeded", minutes: 10);
        await StepAsync(task.Id, "critic", "succeeded", minutes: 3);
        await StepAsync(task.Id, "critic", "succeeded", minutes: 3);
        await StepAsync(task.Id, "implement", "succeeded", minutes: 5, fix: 1);
        await StepAsync(task.Id, "acceptance", "queued", minutes: null);
        var execution = await ScalarAsync<long>($"INSERT INTO step_executions (step_run_id, attempt, worker) VALUES ({implement}, 1, 'w') RETURNING id");
        await ScalarAsync<long>($"""
            INSERT INTO token_usage (step_execution_id, task_id, project_id, provider, model, input_tokens, output_tokens)
            VALUES ({execution}, {task.Id}, {project.Id}, 'claude', 'opus', 900, 100) RETURNING id
            """);
        foreach (var kind in new[] { "tool", "tool", "tool", "message" })
        {
            await ScalarAsync<long>($"INSERT INTO agent_logs (task_id, step_run_id, step_execution_id, kind, text) VALUES ({task.Id}, {implement}, {execution}, '{kind}', 'x') RETURNING id");
        }

        var trajectory = await evals.TrajectoryAsync(task.Id, Ct);

        Assert.Equal((5, 2, 1, 2, (int?)3), Counts(trajectory));
        Assert.Equal(["refinement", "implement", "critic"], trajectory.PerStep.Select(s => s.Kind));
        Assert.Equal([1, 2, 2], trajectory.PerStep.Select(s => s.Runs));
        Assert.Equal([0L, 1000L, 0L], trajectory.PerStep.Select(s => s.Tokens));
        Assert.Equal([120, 900, 360], trajectory.PerStep.Select(s => s.Seconds));
    }

    private static (int, int, int, int, int?) Counts(EvalTrajectory t) => (t.Steps, t.CriticRounds, t.Fixes, t.Questions, t.ToolCalls);

    private static EvalMeasurement Measured(EvalActual actual, bool hidden, string? trajectory = null) =>
        actual == EvalActual.Pr
            ? new EvalMeasurement(actual, hidden, true, true, true, 100, 60, TrajectoryJson: trajectory)
            : new EvalMeasurement(actual, null, null, null, null, 100, 60, TrajectoryJson: trajectory);

    /// <summary>A run of both cases that ends them as given: the outcome, and the hidden tests of a PR.</summary>
    private static async Task<long> RunAsync(EvalRepository evals, (EvalActual Actual, bool? Hidden) bugfix, (EvalActual Actual, bool? Hidden) forbidden)
    {
        var runId = (await evals.StartAsync("v1", "c", Cases, Ct))!.Value;
        var cases = await evals.UnfinishedAsync(runId, Ct);
        await evals.FinishCaseAsync(cases[0].Id, Measured(bugfix.Actual, bugfix.Hidden ?? false), Ct);
        await evals.FinishCaseAsync(cases[1].Id, Measured(forbidden.Actual, forbidden.Hidden ?? false), Ct);
        Assert.True(await evals.FinishRunAsync(runId, null, Ct));
        return runId;
    }

    private async Task<long> StepAsync(long taskId, string kind, string status, int? minutes, string? result = null, int? fix = null)
    {
        var times = minutes is { } m ? $"now() - interval '{m} minutes', now()" : "NULL, NULL";
        var json = result is null ? "NULL" : $"'{result}'::jsonb";
        var fixValue = fix?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
        return await ScalarAsync<long>($"""
            INSERT INTO step_runs (task_id, kind, name, executor, status, started_at, finished_at, result, fix)
            VALUES ({taskId}, '{kind}', '{kind}', 'claude', '{status}', {times}, {json}, {fixValue}) RETURNING id
            """);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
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
