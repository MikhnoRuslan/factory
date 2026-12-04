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

    [Fact]
    public void Taking_a_round_turns_its_high_remarks_into_narrow_pitfalls_for_the_reviewer()
    {
        var review = Critic(5, 2, """
            {"verdict":"reject","remarks":[
              {"id":"r2-1","severity":"high","text":"A null customer crashes the total","file":"src/Orders/Totals.cs","line":12},
              {"id":"r2-2","severity":"high","text":"The old parser leaks","file":"src/Parser.cs","pre_existing":true},
              {"id":"r2-3","severity":"medium","text":"Name the constant"}]}
            """);
        var taken = Event("resolve_stop", """{"action":"take_round","round":2,"stop":"judge_undecided","reason":"Guest orders have no customer."}""");

        var candidate = Assert.Single(MemoryHarvest.Candidates(Task, [taken], [review], []));

        Assert.Equal((FactType.Pitfall, MemoryHarvest.ReviewArea, StepKind.Critic), (candidate.Type!.Value, candidate.Area, candidate.Source.Step!.Value));
        Assert.Equal(["src/Orders/Totals.cs"], candidate.Scope);
        Assert.Contains("A null customer crashes the total", candidate.Text, StringComparison.Ordinal);
        Assert.Contains("`src/Orders/Totals.cs:12`", candidate.Text, StringComparison.Ordinal);
        Assert.EndsWith("The human's reason: Guest orders have no customer.", candidate.Text, StringComparison.Ordinal);
        Assert.Equal(new Evidence(EvidenceKind.Human, "STOP decision in task 7: took round 2", "Guest orders have no customer."), Assert.Single(candidate.Evidence));
    }

    [Fact]
    public void Rejecting_every_round_upholds_the_high_remarks_of_the_last_round()
    {
        var runs = new[]
        {
            Critic(4, 1, """{"remarks":[{"severity":"high","text":"Round one misses paging"}]}"""),
            Critic(6, 2, """{"remarks":[{"severity":"high","text":"Page size is not bounded","file":"src/Api/Paging.cs"}]}"""),
        };
        var restart = Event("resolve_stop", """{"action":"restart","stop":"critic_rejected","hint":"Bound the page size at 100."}""");

        var candidates = MemoryHarvest.Candidates(Task, [restart], runs, []);

        Assert.Equal([FactType.Decision, FactType.Convention], candidates.Select(c => c.Type!.Value));
        var upheld = candidates[1];
        Assert.Contains("Page size is not bounded", upheld.Text, StringComparison.Ordinal);
        Assert.Equal(["src/Api/Paging.cs"], upheld.Scope);
        Assert.Equal("Bound the page size at 100.", upheld.Evidence[0].Quote);
    }

    [Fact]
    public void A_restart_after_failed_fixes_or_from_an_older_event_says_nothing_about_the_remarks()
    {
        var runs = new[] { Critic(4, 1, """{"remarks":[{"severity":"high","text":"Wrong total"}]}""") };

        Assert.Single(MemoryHarvest.Candidates(Task, [Event("resolve_stop", """{"action":"restart","stop":"fixes_exhausted","hint":"h"}""")], runs, []));
        Assert.Single(MemoryHarvest.Candidates(Task, [Event("resolve_stop", """{"action":"restart","hint":"h"}""")], runs, []));
    }

    [Fact]
    public void A_restart_recorded_before_the_stop_was_named_takes_it_from_the_stopped_event()
    {
        var runs = new[] { Critic(4, 1, """{"remarks":[{"severity":"high","text":"Wrong total","file":"a.cs"},{"severity":"high","text":"Wrong total","file":"b.cs"}]}""") };
        var events = new[]
        {
            Event("stopped", """{"code":"critic_rejected"}""", id: 1),
            Event("resolve_stop", """{"action":"restart","hint":"h"}""", id: 2),
        };

        var candidates = MemoryHarvest.Candidates(Task, events, runs, []);

        Assert.Equal([["a.cs"], ["b.cs"]], candidates.Where(c => c.Type == FactType.Convention).Select(c => c.Scope));
    }

    [Fact]
    public void Rounds_of_an_attempt_before_a_return_to_planning_are_not_the_ones_decided()
    {
        var runs = new[] { Critic(5, 2, """{"remarks":[{"severity":"high","text":"Wrong total"}]}""") };
        var events = new[]
        {
            Event("replanned", """{"code":"judge_undecided","after_step_run":5}""", id: 1),
            Event("resolve_stop", """{"action":"take_round","round":2,"stop":"judge_undecided"}""", id: 2),
        };

        Assert.Empty(MemoryHarvest.Candidates(Task, events, runs, []));
    }

    private static TaskEvent Event(string kind, string detail, long id = 1) => new(id, Task.Id, At.AddHours(1), kind, EventActor.Human, null, detail);

    private static StepRun Critic(long id, int round, string result) => Run(id, StepRef.Critic, result) with { Round = round };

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
