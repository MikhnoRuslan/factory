using System.Text.Json;

namespace AgentRunner.Poc.Agents;

/// <summary>One step run request: everything an agent backend needs to run a single headless session.</summary>
public sealed record AgentRequest(
    string WorkDir,
    string Prompt,
    string Model,
    string Effort,
    string SchemaPath,
    string? RulesFilePath,
    TimeSpan Timeout,
    string LogPath);

public sealed record TokenUsage(long Input, long CachedRead, long CacheWrite, long Output)
{
    public static readonly TokenUsage Zero = new(0, 0, 0, 0);
    public long Total => Input + CachedRead + CacheWrite + Output;
}

/// <summary>Subscription limit snapshot reported by the CLI (only Claude Code reports it today).</summary>
public sealed record RateLimitInfo(string Status, double? FiveHourUtilization, double? SevenDayUtilization);

public enum RunOutcome
{
    Succeeded,
    AgentError,
    TimedOut,
    Cancelled,
    ProcessFailed,
}

public sealed record AgentEvent(DateTimeOffset At, string Kind, string Text);

public sealed record AgentResult(
    RunOutcome Outcome,
    int? ExitCode,
    TimeSpan Duration,
    JsonElement? StructuredOutput,
    TokenUsage Usage,
    RateLimitInfo? RateLimit,
    string? AuthSource,
    string? Model,
    decimal? EquivalentCostUsd,
    IReadOnlyList<AgentEvent> Events,
    string? Error);

public interface IAgentBackend
{
    string Name { get; }

    Task<AgentResult> RunAsync(AgentRequest request, CancellationToken cancellationToken);
}
