using Factory.Api.Api;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Api.Tests;

/// <summary>The story of an eval case on the Evals screen: what each step said, in the order things happened.</summary>
public sealed class EvalStoryViewsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static StepRun Run(long id, StepRef step, int minute, string? result, string? verdict = null, int? round = null, string? error = null) => new()
    {
        Id = id,
        TaskId = 7,
        Step = step,
        Name = step.Kind.ToString(),
        Executor = step.Kind == StepKind.Acceptance ? Executor.Tool : Executor.Claude,
        Status = error is null ? StepRunStatus.Succeeded : StepRunStatus.Failed,
        Round = round,
        Attempt = 1,
        Verdict = verdict,
        ResultJson = result,
        Error = error,
        CreatedAt = Start.AddMinutes(minute),
        StartedAt = Start.AddMinutes(minute),
        FinishedAt = Start.AddMinutes(minute + 1),
    };

    [Fact]
    public void Questions_carry_the_answers_given_after_them_and_human_actions_fall_between_steps()
    {
        var runs = new[]
        {
            Run(1, StepRef.Refinement, 0, """{"summary":"Unclear","questions":[{"id":"q1","text":"Keep old numbers?"},{"id":"q2","text":"Which format?"}]}"""),
            Run(2, StepRef.Refinement, 10, """{"summary":"Clear now","questions":[]}"""),
            Run(3, StepRef.Planning, 12, """{"summary":"Plan","steps":["Add a test","Fix the parser"],"files":[],"risks":[]}"""),
        };
        var events = new[]
        {
            new TaskEvent(11, 7, Start.AddMinutes(5), "answer_questions", EventActor.Human, null, """{"answers":{"q1":"Yes"}}"""),
            new TaskEvent(12, 7, Start.AddMinutes(14), "approve_plan", EventActor.Human, 3, "{}"),
            new TaskEvent(13, 7, Start.AddMinutes(2), "step_started", EventActor.Worker, 1, null),
            new TaskEvent(14, 7, Start.AddMinutes(20), "stopped", EventActor.Orchestrator, null, """{"code":"judge_undecided","message":"The judge could not choose"}"""),
        };

        var story = EvalStoryViews.Entries(runs, events, [], new Dictionary<long, long> { [3] = 1500 });

        Assert.Equal(["1", "2", "3", "event-12", "event-14"], story.Select(e => e.Id));
        Assert.Equal([new EvalStoryQuestionDto("Keep old numbers?", "Yes"), new EvalStoryQuestionDto("Which format?", null)], story[0].Questions);
        Assert.Equal(("Plan", 1500L), (story[2].Summary, story[2].Tokens));
        Assert.Equal(["Add a test", "Fix the parser"], story[2].Points);
        Assert.Equal(("event", "approve_plan", "human"), (story[3].Kind, story[3].Name, story[3].Executor));
        Assert.Equal(("stopped", "judge_undecided", "The judge could not choose"), (story[4].Name, story[4].Verdict, story[4].Summary));
    }

    [Fact]
    public void Critic_remarks_judge_rationale_failed_gates_and_errors_are_told()
    {
        const string report = """
            {
              "preparation": { "status": "ready", "build": [] },
              "gates": [
                { "kind": "unit", "status": "failed", "duration_s": 3, "summary": "2 of 12 failed", "known_failures": [] },
                { "kind": "lint", "status": "passed", "duration_s": 1, "summary": "", "known_failures": [] }
              ]
            }
            """;
        var runs = new[]
        {
            Run(1, StepRef.Critic, 0, """{"verdict":"reject","summary":"Overwrites a PDF","remarks":[{"severity":"high","text":"Number collision","file":"src/Invoice.cs","line":42}]}""", "reject", 1),
            Run(2, StepRef.Judge, 2, """{"verdict":"undecided","preferred_round":null,"rationale":"Neither round is safe"}""", "undecided"),
            Run(3, StepRef.Acceptance, 4, null, "fail"),
            Run(4, StepRef.Implement, 6, null, error: "agent timed out"),
            Run(5, StepRef.Custom("docs"), 8, """{"verdict":"pass","summary":"Docs fine","details":"README updated"}"""),
        };
        var acceptance = new[] { new AcceptanceReportRow(1, 7, 3, 0, "abc", false, null, null, report, Start) };

        var story = EvalStoryViews.Entries(runs, [], acceptance, new Dictionary<long, long>());

        Assert.Equal(new RemarkDto("high", "Number collision", "src/Invoice.cs", 42), Assert.Single(story[0].Remarks));
        Assert.Equal(("reject", 1), (story[0].Verdict, story[0].Round));
        Assert.Equal("Neither round is safe", story[1].Summary);
        Assert.Equal(["Unit tests: 2 of 12 failed"], story[2].Points);
        Assert.Equal(("failed", "agent timed out"), (story[3].State, story[3].Error));
        Assert.Equal(["README updated"], story[4].Points);
    }
}
