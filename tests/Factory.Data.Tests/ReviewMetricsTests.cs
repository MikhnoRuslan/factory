using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Data.Tests;

/// <summary>The reviewer's metrics from the task journal and the critic runs (T-038).</summary>
public sealed class ReviewMetricsTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddDays(1);

    [Fact]
    public void Counts_stops_over_rounds_overruled_remarks_and_rounds_per_task()
    {
        var critics = new[]
        {
            // Task 1: rejected twice, a human took round 2 over its two high remarks.
            Critic(1, 10, 1, "reject", """{"remarks":[{"severity":"high","text":"a"}]}"""),
            Critic(1, 11, 2, "reject", """{"remarks":[{"severity":"high","text":"b"},{"severity":"high","text":"c"},{"severity":"low","text":"d"}]}"""),
            // Task 2: accepted in round 2; a fix review does not count as a round.
            Critic(2, 20, 1, "reject", """{"remarks":[]}"""),
            Critic(2, 21, 2, "accept", """{"remarks":[]}"""),
            Critic(2, 22, 2, "accept", """{"remarks":[]}""") with { Fix = 1 },
            // Task 3: went back to Planning, then a human rejected every round of the new attempt.
            Critic(3, 30, 1, "reject", """{"remarks":[{"severity":"high","text":"e"}]}"""),
            Critic(3, 32, 1, "reject", """{"remarks":[{"severity":"high","text":"f"}]}"""),
        };
        var events = new[]
        {
            Event(1, 100, "stopped", """{"code":"judge_undecided"}"""),
            Event(1, 101, "resolve_stop", """{"action":"take_round","round":2,"stop":"judge_undecided"}"""),
            Event(3, 300, "replanned", """{"code":"critic_rejected","after_step_run":31}"""),
            Event(3, 301, "stopped", """{"code":"critic_rejected"}"""),
            Event(3, 302, "resolve_stop", """{"action":"restart","stop":"critic_rejected","hint":"h"}"""),
            Event(2, 200, "stopped", """{"code":"fixes_exhausted"}"""),
        };

        var stats = ReviewMetrics.Compute(events, critics);

        Assert.Equal((3, 2, 1), (stats.Tasks, stats.RoundStops, stats.Replanned));
        Assert.Equal((3, 2), (stats.HighDecided, stats.HighOverruled));
        Assert.Equal(2.0, stats.RoundsPerTask);
        Assert.Equal(2.0, stats.RoundsToAccept);
    }

    [Fact]
    public void Without_reviews_the_averages_are_empty()
    {
        var stats = ReviewMetrics.Compute([], []);

        Assert.Equal(new ReviewStats(0, 0, 0, 0, 0, null, null), stats);
    }

    private static TaskEvent Event(long task, long id, string kind, string detail) => new(id, task, At.AddHours(1), kind, EventActor.Human, null, detail);

    private static StepRun Critic(long task, long id, int round, string verdict, string result) => new()
    {
        Id = id,
        TaskId = task,
        Step = StepRef.Critic,
        Name = "Critic",
        Executor = Executor.Codex,
        Status = StepRunStatus.Succeeded,
        Round = round,
        Attempt = 1,
        Verdict = verdict,
        ResultJson = result,
        CreatedAt = At,
    };
}
