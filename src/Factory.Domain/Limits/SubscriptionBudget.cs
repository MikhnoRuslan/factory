namespace Factory.Domain.Limits;

/// <summary>Status of a subscription limit window, as stored (<c>allowed</c>, <c>near_limit</c>, <c>blocked</c>).</summary>
public enum LimitStatus
{
    Allowed,
    NearLimit,
    Blocked,
}

/// <summary>
/// The latest reading of one limit window of a provider: <paramref name="UsedPercent"/> of the window (0–100 and
/// beyond), when it resets, and when it was read.
/// </summary>
public sealed record LimitWindowReading(string Window, decimal UsedPercent, LimitStatus Status, DateTimeOffset? ResetsAt, DateTimeOffset At);

/// <summary>The factory's share of a subscription (ADR-0004, T-028).</summary>
public sealed record SubscriptionBudgetOptions
{
    /// <summary>
    /// Share of every limit window the factory may use, in percent. At this point new steps of the provider wait in
    /// the queue until the window resets; the rest is left to the people on the same subscription.
    /// </summary>
    public decimal BudgetPercent { get; init; } = 90m;

    /// <summary>From this share on the limits panel shows the provider as close to its limit.</summary>
    public decimal WarnPercent { get; init; } = 75m;

    /// <summary>
    /// A window over budget without a reset time holds steps this long after its reading; then one step goes to get a
    /// fresh reading.
    /// </summary>
    public TimeSpan ProbeAfter { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>Where a provider stands against the factory's budget.</summary>
/// <param name="Status">For the limits panel: <see cref="LimitStatus.Blocked"/> while new steps wait.</param>
/// <param name="Paused">New steps of the provider wait in the queue.</param>
/// <param name="PausedBy">The window that holds the steps longest.</param>
/// <param name="ResumesAt">When steps go again: the latest end of the windows over budget.</param>
public sealed record BudgetState(LimitStatus Status, bool Paused, string? PausedBy, DateTimeOffset? ResumesAt)
{
    public static readonly BudgetState Open = new(LimitStatus.Allowed, false, null, null);
}

/// <summary>
/// The factory's budget over subscription limit readings (ADR-0004, T-028). A window is over budget when the CLI said
/// it is blocked or its use reached <see cref="SubscriptionBudgetOptions.BudgetPercent"/>; a window whose reset time
/// has passed has reset and no longer counts. Readings come only with agent runs, so an old reading is trusted until
/// its window resets.
/// </summary>
public static class SubscriptionBudget
{
    public static BudgetState Evaluate(IEnumerable<LimitWindowReading> readings, SubscriptionBudgetOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(readings);
        ArgumentNullException.ThrowIfNull(options);

        var current = readings.Where(r => r.ResetsAt is not { } reset || reset > now).ToList();
        var holds = current
            .Where(r => r.Status == LimitStatus.Blocked || r.UsedPercent >= options.BudgetPercent)
            .Select(r => (r.Window, Until: r.ResetsAt ?? r.At + options.ProbeAfter))
            .Where(h => h.Until > now)
            .OrderByDescending(h => h.Until)
            .ToList();
        if (holds.Count > 0)
        {
            return new BudgetState(LimitStatus.Blocked, true, holds[0].Window, holds[0].Until);
        }

        var near = current.Any(r => r.Status != LimitStatus.Allowed || r.UsedPercent >= options.WarnPercent);
        return near ? BudgetState.Open with { Status = LimitStatus.NearLimit } : BudgetState.Open;
    }
}
