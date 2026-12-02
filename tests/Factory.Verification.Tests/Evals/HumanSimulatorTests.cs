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
    [InlineData("tests/TextUtils.Tests/SlugTests.cs", false)]
    [InlineData("src/TextUtils/Slug.cs", true)]
    public void Must_not_change_is_checked_against_the_changed_files(string changed, bool kept) =>
        Assert.Equal(kept, EvalMeasurer.MustNotChangeKept(["tests/TextUtils.Tests/SlugTests.cs", "src/Shop.Orders/Payments/**"], [changed, "README.md"]));

    [Fact]
    public void A_protected_folder_covers_its_files() =>
        Assert.False(EvalMeasurer.MustNotChangeKept(["src/Shop.Orders/Payments/**"], ["src/Shop.Orders/Payments/RetryPolicy.cs"]));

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
