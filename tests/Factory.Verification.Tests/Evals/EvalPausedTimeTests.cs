using Factory.Domain;
using Factory.Domain.Limits;
using Factory.Domain.Pipeline;
using Factory.Verification.Evals;

namespace Factory.Verification.Tests.Evals;

/// <summary>
/// Time a person paused an eval run for, or the factory was down (T-037), is not the case's time (its timeout and its
/// minutes).
/// </summary>
public sealed class EvalPausedTimeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Active_time_leaves_out_the_pause_and_ends_when_the_task_ended()
    {
        var running = new FactoryTask
        {
            Id = 1,
            ProjectId = 1,
            Source = TaskSource.Manual,
            Title = "t",
            Description = "",
            Status = FactoryTaskStatus.Running,
            CreatedAt = T0,
            UpdatedAt = T0,
        };

        Assert.Equal(TimeSpan.FromMinutes(30), EvalHarness.ActiveTime(running, 90 * 60, T0.AddMinutes(120)));
        Assert.Equal(TimeSpan.FromMinutes(20), EvalHarness.ActiveTime(running with { FinishedAt = T0.AddMinutes(20) }, 0, T0.AddMinutes(120)));
    }

    [Fact]
    public void A_case_out_of_time_while_its_step_waits_for_the_provider_is_a_provider_failure()
    {
        StepRun Step(StepRunStatus status, string? error) => new()
        {
            Id = 1,
            TaskId = 1,
            Step = StepRef.Implement,
            Name = "implement",
            Executor = Executor.Codex,
            Status = status,
            Attempt = 2,
            Error = error,
            CreatedAt = T0,
        };

        var waiting = EvalHarness.TimeoutError(TimeSpan.FromMinutes(180), [Step(StepRunStatus.Queued, "Codex subscription limit: You've hit your usage limit.")]);
        var slow = EvalHarness.TimeoutError(TimeSpan.FromMinutes(180), [Step(StepRunStatus.Running, null)]);

        Assert.StartsWith("The case did not end within 180 min.", waiting, StringComparison.Ordinal);
        Assert.True(ProviderErrors.IsProviderFailure(waiting));
        Assert.Equal("The case did not end within 180 min.", slow);
        Assert.False(ProviderErrors.IsProviderFailure(slow));
    }

    private static readonly TimeSpan After = TimeSpan.FromMinutes(3);

    [Fact]
    public void A_gap_in_the_alive_marks_is_downtime_that_the_case_does_not_count()
    {
        // The factory was off for 9 hours: the whole gap is left out, as a pause would be (bugfix-006 of run 3).
        Assert.Equal(TimeSpan.FromHours(9), EvalHarness.Downtime(T0, T0.AddHours(9), null, After));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_harness_s_own_loop_is_not_downtime(int minutes) =>
        Assert.Equal(TimeSpan.Zero, EvalHarness.Downtime(T0, T0.AddMinutes(minutes), null, After));

    [Fact]
    public void A_case_seen_for_the_first_time_has_no_downtime() =>
        Assert.Equal(TimeSpan.Zero, EvalHarness.Downtime(null, T0, null, After));

    [Fact]
    public void Only_the_downtime_before_the_task_ended_counts()
    {
        Assert.Equal(TimeSpan.FromHours(1), EvalHarness.Downtime(T0, T0.AddHours(5), T0.AddHours(1), After));
        Assert.Equal(TimeSpan.Zero, EvalHarness.Downtime(T0, T0.AddHours(5), T0.AddMinutes(-1), After));
    }

    [Fact]
    public void Downtime_added_to_the_paused_seconds_leaves_the_case_its_own_time()
    {
        var running = new FactoryTask
        {
            Id = 1,
            ProjectId = 1,
            Source = TaskSource.Manual,
            Title = "t",
            Description = "",
            Status = FactoryTaskStatus.Running,
            CreatedAt = T0,
            UpdatedAt = T0,
        };

        // 40 minutes of work, 12 hours off, 20 minutes of work: 60 minutes count against the 180-minute limit.
        var down = EvalHarness.Downtime(T0.AddMinutes(40), T0.AddMinutes(40).AddHours(12), null, After);
        Assert.Equal(TimeSpan.FromMinutes(60), EvalHarness.ActiveTime(running, (int)down.TotalSeconds, T0.AddMinutes(60).AddHours(12)));
    }
}
