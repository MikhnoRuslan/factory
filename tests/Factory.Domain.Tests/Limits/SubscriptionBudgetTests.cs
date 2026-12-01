using Factory.Domain.Limits;

namespace Factory.Domain.Tests.Limits;

/// <summary>The factory's budget over subscription limit readings (T-028).</summary>
public sealed class SubscriptionBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly SubscriptionBudgetOptions Options = new() { BudgetPercent = 90m, WarnPercent = 75m, ProbeAfter = TimeSpan.FromHours(1) };

    [Fact]
    public void No_readings_leave_the_provider_open()
    {
        Assert.Equal(BudgetState.Open, SubscriptionBudget.Evaluate([], Options, Now));
    }

    [Fact]
    public void Use_below_the_warning_is_allowed()
    {
        var state = SubscriptionBudget.Evaluate([Reading("five_hour", 40m), Reading("seven_day", 20m)], Options, Now);

        Assert.Equal(BudgetState.Open, state);
    }

    [Theory]
    [InlineData(75, LimitStatus.Allowed)]
    [InlineData(10, LimitStatus.NearLimit)]
    public void Use_over_the_warning_or_a_warning_from_the_cli_is_near_the_limit(int used, LimitStatus status)
    {
        var state = SubscriptionBudget.Evaluate([Reading("five_hour", used, status)], Options, Now);

        Assert.Equal((LimitStatus.NearLimit, false), (state.Status, state.Paused));
    }

    [Fact]
    public void Window_at_the_budget_pauses_new_steps_until_it_resets()
    {
        var reset = Now.AddHours(2);

        var state = SubscriptionBudget.Evaluate([Reading("five_hour", 90m, resetsAt: reset), Reading("seven_day", 30m)], Options, Now);

        Assert.Equal(new BudgetState(LimitStatus.Blocked, true, "five_hour", reset), state);
    }

    [Fact]
    public void Window_rejected_by_the_cli_pauses_even_below_the_budget()
    {
        var state = SubscriptionBudget.Evaluate([Reading("seven_day", 50m, LimitStatus.Blocked, Now.AddDays(3))], Options, Now);

        Assert.Equal((true, "seven_day", Now.AddDays(3)), (state.Paused, state.PausedBy, state.ResumesAt));
    }

    [Fact]
    public void Steps_wait_for_the_window_that_resets_last()
    {
        var state = SubscriptionBudget.Evaluate(
            [Reading("five_hour", 95m, resetsAt: Now.AddHours(1)), Reading("seven_day_opus", 92m, resetsAt: Now.AddDays(2))], Options, Now);

        Assert.Equal(("seven_day_opus", Now.AddDays(2)), (state.PausedBy, state.ResumesAt));
    }

    [Fact]
    public void Window_whose_reset_time_passed_no_longer_counts()
    {
        var state = SubscriptionBudget.Evaluate([Reading("five_hour", 100m, LimitStatus.Blocked, Now.AddMinutes(-1))], Options, Now);

        Assert.Equal(BudgetState.Open, state);
    }

    [Fact]
    public void Window_without_a_reset_time_holds_steps_until_a_probe_is_due()
    {
        var fresh = SubscriptionBudget.Evaluate([Reading("five_hour", 95m, at: Now.AddMinutes(-10))], Options, Now);
        var old = SubscriptionBudget.Evaluate([Reading("five_hour", 95m, at: Now.AddHours(-2))], Options, Now);

        Assert.Equal((true, Now.AddMinutes(50)), (fresh.Paused, fresh.ResumesAt));
        Assert.Equal((LimitStatus.NearLimit, false), (old.Status, old.Paused));
    }

    [Fact]
    public void Budget_is_configurable()
    {
        var state = SubscriptionBudget.Evaluate([Reading("five_hour", 60m, resetsAt: Now.AddHours(1))], Options with { BudgetPercent = 60m }, Now);

        Assert.True(state.Paused);
    }

    private static LimitWindowReading Reading(
        string window, decimal used, LimitStatus status = LimitStatus.Allowed, DateTimeOffset? resetsAt = null, DateTimeOffset? at = null) =>
        new(window, used, status, resetsAt, at ?? Now.AddMinutes(-5));
}
