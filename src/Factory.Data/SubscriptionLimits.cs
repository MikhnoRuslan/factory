using Factory.Domain.Limits;
using Factory.Domain.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>A provider's limits for the limits panel (T-028).</summary>
/// <param name="Provider"><c>claude</c> or <c>codex</c>.</param>
/// <param name="Budget">Where the provider stands against the factory's budget; paused means its new steps wait.</param>
/// <param name="Windows">The latest reading of each window the CLI reported (Codex reports none, PoC-1).</param>
/// <param name="TokensToday">All four token counters of the provider since local midnight.</param>
/// <param name="WaitingTaskIds">Running tasks whose next step waits in the queue for this provider's limit.</param>
public sealed record ProviderLimits(
    string Provider, BudgetState Budget, IReadOnlyList<RateLimitReading> Windows, long TokensToday, IReadOnlyList<long> WaitingTaskIds)
{
    /// <summary>The latest reading of a window (<c>five_hour</c>, <c>seven_day</c>, ...), if the CLI reported it.</summary>
    public RateLimitReading? this[string window] => Windows.FirstOrDefault(w => w.Window == window);
}

/// <summary>Subscription limits of both providers and the factory's budget, as of <paramref name="At"/>.</summary>
public sealed record SubscriptionLimitsSnapshot(DateTimeOffset At, decimal BudgetPercent, ProviderLimits Claude, ProviderLimits Codex);

/// <summary>
/// The factory's budget over subscription limits (ADR-0004, T-028): the agent worker claims no new steps of a provider
/// whose window is over budget, and the limits panel shows the readings, the pause and the tasks that wait.
/// </summary>
public sealed class SubscriptionLimits(NpgsqlDataSource dataSource, AgentRunRepository runs, SubscriptionBudgetOptions options, TimeProvider time)
{
    private static readonly string[] Providers = ["claude", "codex"];

    public SubscriptionBudgetOptions Options => options;

    /// <summary>The agent executors whose new steps wait for a window to reset.</summary>
    public async Task<IReadOnlySet<Executor>> PausedExecutorsAsync(CancellationToken cancellationToken = default)
    {
        var budgets = Evaluate(await runs.LatestRateLimitsAsync(cancellationToken));
        return budgets.Where(b => b.Value.Paused).Select(b => DbValues.Executor.FromDb(b.Key)).ToHashSet();
    }

    /// <summary>Everything the limits panel shows: readings, budget state, today's tokens and the waiting tasks.</summary>
    public async Task<SubscriptionLimitsSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var readings = await runs.LatestRateLimitsAsync(cancellationToken);
        var budgets = Evaluate(readings);
        var tokens = await TokensSinceAsync(LocalMidnight(now), cancellationToken);
        var paused = budgets.Where(b => b.Value.Paused).Select(b => b.Key).ToArray();
        var waiting = paused.Length == 0 ? [] : await WaitingTasksAsync(paused, cancellationToken);

        ProviderLimits Provider(string provider) => new(
            provider,
            budgets[provider],
            [.. readings.Where(r => r.Provider == provider).OrderBy(r => r.Window, StringComparer.Ordinal)],
            tokens.GetValueOrDefault(provider),
            [.. waiting.Where(w => w.Provider == provider).Select(w => w.TaskId)]);

        return new SubscriptionLimitsSnapshot(now, options.BudgetPercent, Provider("claude"), Provider("codex"));
    }

    /// <summary>Tokens per provider (input, cache reads and writes, output) recorded since <paramref name="since"/>.</summary>
    public async Task<IReadOnlyDictionary<string, long>> TokensSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT provider, sum(input_tokens + cache_read_tokens + cache_write_tokens + output_tokens)::bigint
            FROM token_usage WHERE at >= @since GROUP BY provider
            """);
        command.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = since.ToUniversalTime() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            tokens[reader.GetString(0)] = reader.GetInt64(1);
        }

        return tokens;
    }

    /// <summary>Start of the local day, with the offset in force at midnight (not now: a clock change may lie between).</summary>
    private DateTimeOffset LocalMidnight(DateTimeOffset now)
    {
        var zone = time.LocalTimeZone;
        var midnight = TimeZoneInfo.ConvertTime(now, zone).Date;
        return new DateTimeOffset(midnight, zone.IsInvalidTime(midnight) ? zone.GetUtcOffset(now) : zone.GetUtcOffset(midnight));
    }

    private Dictionary<string, BudgetState> Evaluate(IReadOnlyList<RateLimitReading> readings)
    {
        var now = time.GetUtcNow();
        return Providers.ToDictionary(
            p => p,
            p => SubscriptionBudget.Evaluate(
                readings.Where(r => r.Provider == p).Select(r => new LimitWindowReading(
                    r.Window, r.UsedPercent, DbValues.LimitStatus.FromDb(r.Status), r.ResetsAt, r.At ?? now)),
                options,
                now),
            StringComparer.Ordinal);
    }

    private async Task<List<(string Provider, long TaskId)>> WaitingTasksAsync(string[] providers, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT DISTINCT s.executor, s.task_id
            FROM step_runs s JOIN tasks t ON t.id = s.task_id
            WHERE s.status = 'queued' AND s.executor = ANY(@providers) AND t.status = 'running'
            ORDER BY s.task_id
            """);
        command.Parameters.Add(new NpgsqlParameter("providers", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = providers });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var waiting = new List<(string, long)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            waiting.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return waiting;
    }
}
