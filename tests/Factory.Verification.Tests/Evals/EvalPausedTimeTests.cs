using Factory.Domain;
using Factory.Verification.Evals;

namespace Factory.Verification.Tests.Evals;

/// <summary>Time a person paused an eval run for is not the case's time (its timeout and its minutes).</summary>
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
}
