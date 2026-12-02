using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;

namespace Factory.Data.Tests;

/// <summary>What a finished task brings to memory without a model (ADR-0018).</summary>
public sealed class MemoryHarvestTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddDays(1);

    private static readonly FactoryTask Task = new()
    {
        Id = 7,
        ProjectId = 1,
        Source = TaskSource.Manual,
        Title = "Add paging",
        Description = "d",
        Status = FactoryTaskStatus.Done,
        CreatedAt = At,
        UpdatedAt = At,
    };

    [Fact]
    public void Human_answers_become_decisions_with_their_question_and_the_human_as_evidence()
    {
        var refinement = Run(3, StepRef.Refinement, """{"questions":[{"id":"q1","text":"Which page size?"},{"id":"q2","text":"Sort?"}]}""");
        var answered = Event("answer_questions", """{"actor":"local","answers":{"q1":" 50 ","q2":""}}""");

        var candidate = Assert.Single(MemoryHarvest.Candidates(Task, [answered], [refinement], []));

        Assert.Equal((FactSourceKind.HumanAnswer, FactType.Decision, "Which page size: 50"), (candidate.Source.Kind, candidate.Type, candidate.Text));
        Assert.Equal(new Evidence(EvidenceKind.Human, "answer in task 7", "50"), Assert.Single(candidate.Evidence));
    }

    [Fact]
    public void A_restart_hint_after_stop_is_a_decision_and_taking_a_round_is_not()
    {
        var events = new[]
        {
            Event("resolve_stop", """{"action":"take_round","round":2}"""),
            Event("resolve_stop", """{"action":"restart","hint":"Keep the old endpoint for clients."}"""),
        };

        var candidate = Assert.Single(MemoryHarvest.Candidates(Task, events, [], []));

        Assert.Equal(FactSourceKind.HumanDecision, candidate.Source.Kind);
        Assert.EndsWith("Keep the old endpoint for clients.", candidate.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_acceptance_report_gives_tests_failing_on_the_base_and_flaky_ones()
    {
        const string first = """{"gates":[{"kind":"unit","flaky":["Old.Test"],"known_failures":[]}]}""";
        const string last = """
            {"gates":[
              {"kind":"unit","known_failures":["Orders.Totals"],"flaky":["Orders.Clock","(command failed)"]},
              {"kind":"secrets","known_failures":["high github-pat"],"flaky":[]}
            ]}
            """;

        var candidates = MemoryHarvest.Candidates(Task, [], [], [Report(0, first), Report(1, last)]);

        Assert.Equal([(FactType.Pitfall, "Orders.Totals"), (FactType.FlakyTest, "Orders.Clock")], candidates.Select(c => (c.Type!.Value, c.Evidence[0].Quote!)));
        Assert.All(candidates, c => Assert.Equal((FactSourceKind.Acceptance, EvidenceKind.Log), (c.Source.Kind, c.Evidence[0].Kind)));
    }

    private static TaskEvent Event(string kind, string detail) => new(1, Task.Id, At.AddHours(1), kind, EventActor.Human, null, detail);

    private static StepRun Run(long id, StepRef step, string result) => new()
    {
        Id = id,
        TaskId = Task.Id,
        Step = step,
        Name = step.ToString(),
        Executor = Executor.Claude,
        Status = StepRunStatus.Succeeded,
        Attempt = 1,
        ResultJson = result,
        CreatedAt = At,
    };

    private static AcceptanceReportRow Report(int iteration, string json) => new(iteration + 1, Task.Id, 9, iteration, "abc", true, null, null, json, At);
}
