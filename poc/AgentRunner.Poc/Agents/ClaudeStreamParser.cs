using System.Text.Json;

namespace AgentRunner.Poc.Agents;

/// <summary>Parses `claude -p --output-format stream-json --verbose` lines (one JSON object per line).</summary>
public sealed class ClaudeStreamParser
{
    private readonly List<AgentEvent> _events = [];

    public IReadOnlyList<AgentEvent> Events => _events;
    public string? AuthSource { get; private set; }
    public string? Model { get; private set; }
    public RateLimitInfo? RateLimit { get; private set; }
    public TokenUsage Usage { get; private set; } = TokenUsage.Zero;
    public decimal? CostUsd { get; private set; }
    public JsonElement? StructuredOutput { get; private set; }
    public bool ResultSeen { get; private set; }
    public bool IsError { get; private set; }
    public string? ErrorMessage { get; private set; }

    public void OnLine(string line)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(line);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            _events.Add(new AgentEvent(DateTimeOffset.UtcNow, "raw", line));
            return;
        }

        switch (root.GetStringOrNull("type"))
        {
            case "system" when root.GetStringOrNull("subtype") == "init":
                AuthSource = root.GetStringOrNull("apiKeySource");
                Model = root.GetStringOrNull("model");
                _events.Add(Event("init", $"model={Model} auth={AuthSource}"));
                break;
            case "rate_limit_event":
                RateLimit = ParseRateLimit(root.GetProperty("rate_limit_info"));
                break;
            case "assistant":
                foreach (var content in root.GetProperty("message").GetProperty("content").EnumerateArray())
                {
                    var contentType = content.GetStringOrNull("type");
                    if (contentType == "tool_use")
                    {
                        _events.Add(Event("tool", content.GetStringOrNull("name") ?? "?"));
                    }
                    else if (contentType == "text")
                    {
                        _events.Add(Event("message", content.GetStringOrNull("text") ?? string.Empty));
                    }
                }

                break;
            case "result":
                ParseResult(root);
                break;
        }
    }

    private void ParseResult(JsonElement root)
    {
        ResultSeen = true;
        IsError = root.TryGetProperty("is_error", out var isError) && isError.GetBoolean();
        if (IsError)
        {
            ErrorMessage = root.GetStringOrNull("result") ?? root.GetStringOrNull("terminal_reason");
        }

        if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number)
        {
            CostUsd = cost.GetDecimal();
        }

        if (root.TryGetProperty("usage", out var usage))
        {
            Usage = new TokenUsage(
                usage.GetInt64OrZero("input_tokens"),
                usage.GetInt64OrZero("cache_read_input_tokens"),
                usage.GetInt64OrZero("cache_creation_input_tokens"),
                usage.GetInt64OrZero("output_tokens"));
        }

        if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
        {
            StructuredOutput = structured.Clone();
        }

        _events.Add(Event("result", root.GetStringOrNull("subtype") ?? "?"));
    }

    private static RateLimitInfo ParseRateLimit(JsonElement info)
    {
        double? Window(string name) =>
            info.TryGetProperty("unifiedWindows", out var windows)
            && windows.TryGetProperty(name, out var window)
            && window.TryGetProperty("utilization", out var utilization)
                ? utilization.GetDouble()
                : null;

        return new RateLimitInfo(info.GetStringOrNull("status") ?? "unknown", Window("five_hour"), Window("seven_day"));
    }

    private static AgentEvent Event(string kind, string text) => new(DateTimeOffset.UtcNow, kind, text);
}
