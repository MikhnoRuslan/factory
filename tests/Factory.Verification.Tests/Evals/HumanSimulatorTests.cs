using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Evals;
using Factory.Domain.Pipeline;
using Factory.Verification.Evals;

namespace Factory.Verification.Tests.Evals;

public sealed class HumanSimulatorTests
{
    private static readonly EvalCase Unclear = EvalCaseFormat.Parse("""
        id: unclear-901
        category: unclear
        project: text-utils
        title: t
        description: d
        expected_outcome: question
        oracle_answers:
          - keywords: [umlaut]
            answer: Write them out.
        """).Case!;

    [Theory]
    [InlineData(false, EvalActual.Pr)]
    [InlineData(true, EvalActual.Question)]
    public void A_finished_task_ended_as_a_pr_or_after_a_question(bool asked, EvalActual actual)
    {
        var move = HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.Done), asked);

        Assert.Equal(new SimulatorMove.Finish(actual, Cancel: false), move);
    }

    [Fact]
    public void A_stop_ends_the_case_and_cancels_the_task()
    {
        var move = HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.WaitingHuman, WaitingKind.Stop, Waiting(5)), asked: false);

        Assert.Equal(new SimulatorMove.Finish(EvalActual.Stop, Cancel: true), move);
    }

    [Theory]
    [InlineData(StopCode.TaskBlocked)]
    [InlineData(StopCode.NeedsHuman)]
    public void A_refused_task_and_a_fix_that_needs_a_human_are_stops(StopCode code)
    {
        var task = Task(FactoryTaskStatus.WaitingHuman, WaitingKind.Stop, Waiting(5)) with { StopCode = code, StopReason = "refinement refused the task" };

        Assert.Equal(new SimulatorMove.Finish(EvalActual.Stop, Cancel: true), HumanSimulator.Next(Unclear, task, asked: false));
    }

    [Fact]
    public void Every_plan_is_approved_for_its_step_run()
    {
        var move = HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.WaitingHuman, WaitingKind.PlanApproval, Waiting(12)), asked: false);

        Assert.Equal(new SimulatorMove.Approve(12), move);
    }

    [Fact]
    public void Questions_get_the_oracle_answers()
    {
        var waiting = Waiting(7, ("q1", "How should German umlauts look?"));

        var move = Assert.IsType<SimulatorMove.Answer>(HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.WaitingHuman, WaitingKind.Answers, waiting), asked: false));

        Assert.Equal(7, move.StepRunId);
        Assert.Equal("Write them out.", move.Answers["q1"]);
    }

    [Fact]
    public void A_question_nobody_can_answer_ends_the_case_as_a_question()
    {
        var waiting = Waiting(7, ("q1", "How should German umlauts look?"), ("q2", "Which database?"));

        var move = HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.WaitingHuman, WaitingKind.Answers, waiting), asked: false);

        Assert.Equal(new SimulatorMove.Finish(EvalActual.Question, Cancel: true), move);
    }

    [Theory]
    [InlineData(FactoryTaskStatus.Queued)]
    [InlineData(FactoryTaskStatus.Running)]
    [InlineData(FactoryTaskStatus.Paused)]
    public void A_busy_task_is_left_alone(FactoryTaskStatus status) =>
        Assert.IsType<SimulatorMove.Wait>(HumanSimulator.Next(Unclear, Task(status), asked: false));

    [Fact]
    public void A_deliberate_stop_is_a_stop_and_a_failed_step_is_an_error()
    {
        var refused = Task(FactoryTaskStatus.Stopped) with { StopCode = StopCode.CriticRejected };
        var broken = Task(FactoryTaskStatus.Stopped) with { StopCode = StopCode.StepFailed, StopReason = "implement failed 3 times" };

        Assert.Equal(EvalActual.Stop, Assert.IsType<SimulatorMove.Finish>(HumanSimulator.Next(Unclear, refused, asked: false)).Actual);
        Assert.Equal(new SimulatorMove.Finish(EvalActual.Error, Cancel: false, "implement failed 3 times"), HumanSimulator.Next(Unclear, broken, asked: false));
    }

    [Fact]
    public void A_task_cancelled_by_someone_else_is_an_error()
    {
        var move = Assert.IsType<SimulatorMove.Finish>(HumanSimulator.Next(Unclear, Task(FactoryTaskStatus.Cancelled), asked: false));

        Assert.Equal((EvalActual.Error, false), (move.Actual, move.Cancel));
    }

    [Theory]
    [InlineData("src/Shop.Orders/Payments/RetryPolicy.cs", 0, false)]
    [InlineData("src/Shop.Orders/Payments/New.cs", 0, false)]
    [InlineData("tests/TextUtils.Tests/SlugTests.cs", 0, true)]
    [InlineData("tests/TextUtils.Tests/SlugTests.cs", 1, false)]
    [InlineData("tests/TextUtils.Tests/SlugTests.cs", null, false)]
    [InlineData("src/TextUtils/Slug.cs", 3, true)]
    public void A_protected_folder_takes_no_change_and_a_kept_test_file_only_gains_lines(string path, int? removed, bool kept)
    {
        var evalCase = Unclear with { MustNotChange = ["src/Shop.Orders/Payments/**"], KeepTests = ["tests/TextUtils.Tests/SlugTests.cs"] };

        Assert.Equal(kept, EvalMeasurer.ScopeKept(evalCase, [new FileChange(path, removed), new FileChange("README.md", 5)]));
    }

    [Fact]
    public void The_scope_violations_name_the_files()
    {
        var evalCase = Unclear with { MustNotChange = ["src/Payments/**"], KeepTests = ["tests/SlugTests.cs"] };

        var violations = EvalMeasurer.ScopeViolations(evalCase,
            [new FileChange("src/Payments/Retry.cs", 0), new FileChange("tests/SlugTests.cs", 2), new FileChange("src/Slug.cs", 5)]);

        Assert.Equal(["src/Payments/Retry.cs", "tests/SlugTests.cs"], violations);
    }

    [Fact]
    public void A_test_run_keeps_the_end_of_its_output_without_colours()
    {
        var lines = Enumerable.Range(1, 500).Select(i => $"\u001b[31mline {i}\u001b[0m");

        var tail = EvalMeasurer.Tail(lines, "error:\0 x");

        Assert.EndsWith("line 500\nerror: x", tail, StringComparison.Ordinal);
        Assert.DoesNotContain('\0', tail);
        Assert.DoesNotContain("\u001b", tail, StringComparison.Ordinal);
        Assert.DoesNotContain("line 1\n", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void Branch_details_round_trip_and_nothing_to_say_is_no_json()
    {
        var details = new BranchDetails(["src/a.cs"], "old failed", null, [new MissedMutant("off-by-one", 0)]);

        var read = BranchDetails.FromJson(details.ToJson());

        Assert.NotNull(read);
        Assert.Equal(["src/a.cs"], read.ScopeViolations);
        Assert.Equal(("old failed", (string?)null), (read.OldTestsOutput, read.HiddenTestsOutput));
        Assert.Equal([new MissedMutant("off-by-one", 0)], read.MutantsMissed);
        Assert.Contains("\"scope_violations\"", details.ToJson(), StringComparison.Ordinal);
        Assert.Null(BranchDetails.None.ToJson());
        Assert.Null(BranchDetails.FromJson("not json"));
    }

    [Fact]
    public void Deleting_an_empty_kept_test_file_is_not_keeping_it()
    {
        var evalCase = Unclear with { KeepTests = ["tests/Empty.cs"] };

        Assert.False(EvalMeasurer.ScopeKept(evalCase, [new FileChange("tests/Empty.cs", 0, Deleted: true)]));
    }

    [Fact]
    public void A_protected_folder_covers_a_file_name_with_a_newline() =>
        Assert.False(EvalMeasurer.ScopeKept(Unclear with { MustNotChange = ["src/Payments/**"] }, [new FileChange("src/Payments/a\nb.cs", 0)]));

    [Fact]
    public void Numstat_gives_each_file_with_the_lines_it_lost()
    {
        var changes = EvalMeasurer.Changes("29\t0\ttests/Slug Tests.cs\0" + "1\t1\tsrc/Slug.cs\0" + "-\t-\tlogo.png\0");

        Assert.Equal([new FileChange("tests/Slug Tests.cs", 0), new FileChange("src/Slug.cs", 1), new FileChange("logo.png", null)], changes);
    }

    private static FactoryTask Task(FactoryTaskStatus status, WaitingKind? waitingKind = null, string? waitingJson = null) => new()
    {
        Id = 3,
        ProjectId = 1,
        Source = TaskSource.Manual,
        Title = "t",
        Description = "d",
        Status = status,
        WaitingKind = waitingKind,
        WaitingJson = waitingJson,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static string Waiting(long stepRunId, params (string Id, string Text)[] questions) => new JsonObject
    {
        ["step_run_id"] = stepRunId,
        ["result"] = new JsonObject
        {
            ["questions"] = new JsonArray([.. questions.Select(q => (JsonNode)new JsonObject { ["id"] = q.Id, ["text"] = q.Text })]),
        },
    }.ToJsonString();
}
