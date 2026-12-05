using System.Globalization;
using System.Text.Json;

namespace Factory.AgentRunner.Agents;

/// <summary>
/// Codex's subscription limits come only in its session file, not in <c>exec --json</c> (codex-cli 0.172): the
/// <c>token_count</c> events of <c>$CODEX_HOME/sessions/YYYY/MM/DD/rollout-*-&lt;thread id&gt;.jsonl</c> carry
/// <c>rate_limits</c>, a primary (five-hour) and a secondary (weekly) window with the used percent and the reset. The
/// factory reads the latest reading of the account's limit (<c>limit_id</c> <c>codex</c>) after a session and deletes
/// the file: the raw log already has the stream. A window is refused only at 100%: <c>rate_limit_reached_type</c> also
/// names credits and spend caps, which the stream's error tells (<see cref="Domain.Limits.ProviderErrors"/>).
/// </summary>
public static class CodexRollout
{
    /// <summary>The session's limit windows, or null when it wrote none; the session file is removed either way.</summary>
    public static RateLimitInfo? TakeRateLimit(string codexHome, string? threadId)
    {
        // The CLI's thread ids are UUIDs: anything else could match another session's file.
        if (!Guid.TryParse(threadId, out _) || Find(codexHome, threadId!) is not { } file)
        {
            return null;
        }

        // The limits are a reading for the budget: a file that cannot be read never fails the step.
        try
        {
            return ReadRateLimit(File.ReadLines(file));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The windows of the last <c>token_count</c> event that has <c>rate_limits</c>.</summary>
    public static RateLimitInfo? ReadRateLimit(IEnumerable<string> lines)
    {
        JsonElement? latest = null;
        foreach (var line in lines)
        {
            if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("payload", out var payload)
                    && payload.ValueKind == JsonValueKind.Object
                    && payload.GetStringOrNull("type") == "token_count"
                    && payload.TryGetProperty("rate_limits", out var limits)
                    && limits.ValueKind == JsonValueKind.Object
                    && limits.GetStringOrNull("limit_id") is null or "codex")
                {
                    latest = limits.Clone();
                }
            }
            catch (JsonException)
            {
            }
        }

        return latest is { } found ? Windows(found) : null;
    }

    private static RateLimitInfo? Windows(JsonElement limits)
    {
        var windows = new List<RateLimitWindow>();
        foreach (var name in (string[])["primary", "secondary"])
        {
            if (limits.TryGetProperty(name, out var window)
                && window.ValueKind == JsonValueKind.Object
                && window.TryGetProperty("used_percent", out var used) && used.ValueKind == JsonValueKind.Number
                && window.TryGetProperty("window_minutes", out var minutes) && minutes.TryGetInt32(out var length) && length > 0
                && window.TryGetProperty("resets_at", out var at) && at.TryGetInt64(out var seconds)
                && seconds is > 0 and < 253402300799)
            {
                // A window without its reset is left out: a reading that never expires would hold the provider for good.
                var percent = used.GetDouble();
                windows.Add(new RateLimitWindow(WindowName(length), percent / 100, percent >= 100 ? "rejected" : "allowed", DateTimeOffset.FromUnixTimeSeconds(seconds)));
            }
        }

        return windows.Count == 0 ? null : new RateLimitInfo(windows);
    }

    /// <summary>Windows by their length, named as Claude's are (<c>five_hour</c>, <c>seven_day</c>) so the budget and the panel treat both alike.</summary>
    private static string WindowName(int minutes) => minutes switch
    {
        300 => "five_hour",
        10080 => "seven_day",
        _ when minutes % 1440 == 0 => string.Create(CultureInfo.InvariantCulture, $"{minutes / 1440}_day"),
        _ when minutes % 60 == 0 => string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}_hour"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{minutes}_minute"),
    };

    private static string? Find(string codexHome, string threadId)
    {
        var sessions = Path.Combine(codexHome, "sessions");
        if (!Directory.Exists(sessions))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(sessions, $"rollout-*{threadId}.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
