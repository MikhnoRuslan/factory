using System.Text.Json;
using Factory.Domain.Limits;
using Factory.Domain.Pipeline;

namespace Factory.AgentRunner.Agents;

/// <summary>Whether the agent may change files: read-only steps (Refinement, Planning, Critic, Judge) cannot.</summary>
public enum AgentAccess
{
    ReadOnly,
    Write,
}

/// <summary>One headless agent session (ADR-0007: a new session per step, the task through stdin, JSON out).</summary>
/// <param name="RulesOutsideRepo">
/// The rules file is the factory's stored copy (T-036), not the worktree's <c>AGENTS.md</c>: Codex, which reads its
/// rules from the worktree, gets it as <c>AGENTS.override.md</c> for the session.
/// </param>
/// <param name="IdleTimeout">A session that writes nothing for this long is killed as stalled (T-037); null: never.</param>
public sealed record AgentRequest(
    string WorkDir,
    string Prompt,
    string Model,
    string? Effort,
    string SchemaJson,
    AgentAccess Access,
    string? RulesFilePath,
    TimeSpan Timeout,
    string RawLogPath,
    IReadOnlyList<SkillPackage>? Skills = null,
    bool RulesOutsideRepo = false,
    IReadOnlyDictionary<string, string>? Variables = null,
    IReadOnlyList<string>? Secrets = null,
    TimeSpan? IdleTimeout = null);

public sealed record TokenUsage(long Input, long CacheRead, long CacheWrite, long Output)
{
    public static readonly TokenUsage Zero = new(0, 0, 0, 0);

    public long Total => Input + CacheRead + CacheWrite + Output;

    public TokenUsage Add(TokenUsage other) =>
        new(Input + other.Input, CacheRead + other.CacheRead, CacheWrite + other.CacheWrite, Output + other.Output);
}

/// <summary>One subscription limit window (<c>five_hour</c>, <c>seven_day</c>); utilization is a fraction (0.06 = 6%).</summary>
public sealed record RateLimitWindow(string Window, double Utilization, string Status, DateTimeOffset? ResetsAt);

/// <summary>Subscription limit readings by window, the latest of each; only Claude Code reports them (PoC-1).</summary>
public sealed record RateLimitInfo(IReadOnlyList<RateLimitWindow> Windows)
{
    public RateLimitWindow? this[string window] => Windows.FirstOrDefault(w => w.Window == window);
}

public enum RunOutcome
{
    Succeeded,

    /// <summary>The agent ran and reported an error.</summary>
    AgentError,
    TimedOut,

    /// <summary>The session wrote nothing for the idle timeout and was killed as hung (T-037).</summary>
    Stalled,
    Cancelled,

    /// <summary>The CLI exited without a result (crash, missing login, bad arguments).</summary>
    ProcessFailed,
}

public enum AgentEventKind
{
    Init,
    Tool,
    Message,
    Result,
    Error,
    Raw,
}

public sealed record AgentEvent(DateTimeOffset At, AgentEventKind Kind, string Text);

/// <param name="ErrorKind">
/// What the CLI's own error event or result says about the provider (T-037), read from its text and type; only for a
/// run that did not succeed. A limit or a transient failure makes the step wait instead of spending an attempt.
/// </param>
public sealed record AgentResult(
    RunOutcome Outcome,
    int? ExitCode,
    TimeSpan Duration,
    JsonElement? StructuredOutput,
    TokenUsage Usage,
    RateLimitInfo? RateLimit,
    string? SessionId,
    string? Model,
    decimal? EquivalentCostUsd,
    string? Error,
    ProviderErrorKind ErrorKind = ProviderErrorKind.None);

/// <summary>
/// A coding agent CLI behind one interface (ADR-0004): switching to an API key or an SDK replaces the adapter only.
/// Events are reported as they come, so the log reaches the UI while the agent works.
/// </summary>
public interface IAgentBackend
{
    Executor Executor { get; }

    Task<AgentResult> RunAsync(AgentRequest request, Action<AgentEvent> onEvent, CancellationToken cancellationToken);
}

internal static class JsonElementExtensions
{
    public static string? GetStringOrNull(this JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static long GetInt64OrZero(this JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : 0;
}
