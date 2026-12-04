using System.Globalization;
using System.Text.RegularExpressions;

namespace Factory.Domain.Limits;

/// <summary>What an agent CLI's error says about the provider behind it (T-037).</summary>
public enum ProviderErrorKind
{
    /// <summary>Nothing the provider caused, as far as the text tells: the ordinary failure of a step.</summary>
    None,

    /// <summary>The subscription's limit, quota or credits ran out (429): the step waits for them, an attempt is not spent.</summary>
    Limit,

    /// <summary>The provider is overloaded or unavailable (503, 529): the step waits a moment, an attempt is not spent.</summary>
    Transient,

    /// <summary>The CLI is not logged in or its login expired: no retry helps until a person logs in again.</summary>
    Auth,

    /// <summary>The conversation outgrew the model's context window: a retry of the same step meets it again.</summary>
    ContextOverflow,

    /// <summary>The answer was cut off at the output length limit: one more run, asked to be shorter, usually does it.</summary>
    Truncated,
}

/// <summary>
/// Reads the error text (and the error type, when the CLI gives one) of an agent session (T-037). Only repeatable
/// provider errors count as a limit or a transient failure; a login error and a context overflow go the ordinary way
/// of a failed step. Codex reports the end of its credits only as an error event, without the limit windows Claude
/// Code reports (PoC-1).
/// </summary>
public static partial class ProviderErrors
{
    /// <summary>The window a limit read from an error is recorded under, when the CLI reported no window of its own.</summary>
    public const string LimitWindow = "usage_limit";

    /// <summary>The window an overloaded or unavailable provider is recorded under: a short hold, then a new try.</summary>
    public const string UnavailableWindow = "provider_unavailable";

    public static ProviderErrorKind Classify(string? message, string? type = null)
    {
        var text = $"{type} {message}";
        if (string.IsNullOrWhiteSpace(text))
        {
            return ProviderErrorKind.None;
        }

        // The specific kinds first: a cut-off answer or a full context window may mention tokens and limits too.
        return Truncated().IsMatch(text) ? ProviderErrorKind.Truncated
            : ContextOverflow().IsMatch(text) ? ProviderErrorKind.ContextOverflow
            : Auth().IsMatch(text) ? ProviderErrorKind.Auth
            : Limit().IsMatch(text) ? ProviderErrorKind.Limit
            : Transient().IsMatch(text) ? ProviderErrorKind.Transient
            : ProviderErrorKind.None;
    }

    /// <summary>A limit or a transient failure: the step waits and the attempt is not spent.</summary>
    public static bool IsRepeatable(ProviderErrorKind kind) => kind is ProviderErrorKind.Limit or ProviderErrorKind.Transient;

    /// <summary>
    /// The provider, not the task, is why a step failed: its limit, an outage, or a lost login. The eval harness pauses
    /// its run on such an error instead of letting the next case meet it too.
    /// </summary>
    public static bool IsProviderFailure(string? message) =>
        Classify(message) is ProviderErrorKind.Limit or ProviderErrorKind.Transient or ProviderErrorKind.Auth;

    /// <summary>
    /// When the limit an error names resets, if it says: "try again in 2 days 3 hours 5 minutes", "in 45 seconds",
    /// "resets_in_seconds": 3600. Null when the text gives no time.
    /// </summary>
    public static DateTimeOffset? ResetsAt(string? message, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        if (ResetsInSeconds().Match(message) is { Success: true } seconds
            && long.TryParse(seconds.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return now.AddSeconds(value);
        }

        var tryAgain = TryAgainIn().Match(message);
        if (!tryAgain.Success)
        {
            return null;
        }

        var total = TimeSpan.Zero;
        foreach (Match part in Duration().Matches(tryAgain.Groups[1].Value))
        {
            var amount = double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);
            total += part.Groups[2].Value.ToLowerInvariant() switch
            {
                var unit when unit.StartsWith('d') => TimeSpan.FromDays(amount),
                var unit when unit.StartsWith('h') => TimeSpan.FromHours(amount),
                var unit when unit.StartsWith('m') => TimeSpan.FromMinutes(amount),
                _ => TimeSpan.FromSeconds(amount),
            };
        }

        return total > TimeSpan.Zero ? now + total : null;
    }

    [GeneratedRegex(@"output token maximum|max_output_tokens|max_tokens|response (was )?truncated|incomplete response", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Truncated();

    [GeneratedRegex(@"context window|context_length_exceeded|maximum context length|prompt is too long|input is too long|context_window_exceeded", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextOverflow();

    [GeneratedRegex(@"(?:http|status|error|code)\W{0,3}401\b|unauthori[sz]ed|not logged in|please (log|sign) ?in|/login\b|invalid api key|authentication_error|invalid_grant|refresh token|access token (could not|has expired|expired)|token_expired|usage_not_included|to use codex with your chatgpt plan", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Auth();

    [GeneratedRegex(@"(?:http|status|error|code)\W{0,3}429\b|too many requests|\brate[ _-]limit|\busage[ _-]limit|\bquota\b|insufficient_quota|\bcredits\b|credit balance|limit reached|hit your limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Limit();

    [GeneratedRegex(@"(?:http|status|error|code)\W{0,3}5(?:0[234]|29)\b|overloaded|service unavailable|server_is_overloaded|at capacity|temporarily unavailable|bad gateway|slow_down", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Transient();

    [GeneratedRegex(@"resets?_in_seconds""?\s*[:=]\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetsInSeconds();

    [GeneratedRegex(@"try again in ((?:\s*,?\s*(?:and\s+)?\d+(?:\.\d+)?\s*(?:days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b)+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TryAgainIn();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Duration();
}
