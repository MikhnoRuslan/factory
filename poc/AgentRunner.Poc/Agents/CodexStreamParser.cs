using System.Text.Json;

namespace AgentRunner.Poc.Agents;

/// <summary>Parses `codex exec --json` JSONL events. The final structured answer is read from the `-o` file.</summary>
public sealed class CodexStreamParser
{
    private readonly List<AgentEvent> _events = [];

    public IReadOnlyList<AgentEvent> Events => _events;
    public string? ThreadId { get; private set; }
    public TokenUsage Usage { get; private set; } = TokenUsage.Zero;
    public bool TurnCompleted { get; private set; }
    public bool Failed { get; private set; }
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
            case "thread.started":
                ThreadId = root.GetStringOrNull("thread_id");
                _events.Add(Event("init", $"thread={ThreadId}"));
                break;
            case "item.completed":
                OnItemCompleted(root.GetProperty("item"));
                break;
            case "turn.completed":
                TurnCompleted = true;
                AccumulateUsage(root.GetProperty("usage"));
                _events.Add(Event("result", "turn.completed"));
                break;
            case "turn.failed":
                Failed = true;
                ErrorMessage = root.TryGetProperty("error", out var error) ? error.GetStringOrNull("message") : "turn.failed";
                _events.Add(Event("error", ErrorMessage ?? "turn.failed"));
                break;
            case "error":
                Failed = true;
                ErrorMessage = root.GetStringOrNull("message") ?? "error";
                _events.Add(Event("error", ErrorMessage));
                break;
        }
    }

    private void OnItemCompleted(JsonElement item)
    {
        switch (item.GetStringOrNull("type"))
        {
            case "agent_message":
                _events.Add(Event("message", item.GetStringOrNull("text") ?? string.Empty));
                break;
            case "command_execution":
                _events.Add(Event("tool", $"exec exit={item.GetInt64OrZero("exit_code")}: {item.GetStringOrNull("command")}"));
                break;
            case "file_change":
                var paths = item.TryGetProperty("changes", out var changes)
                    ? string.Join(", ", changes.EnumerateArray().Select(c => c.GetStringOrNull("path")))
                    : string.Empty;
                _events.Add(Event("tool", $"file_change: {paths}"));
                break;
        }
    }

    private void AccumulateUsage(JsonElement usage)
    {
        // Codex reports cached tokens as a subset of input tokens.
        var input = usage.GetInt64OrZero("input_tokens");
        var cached = usage.GetInt64OrZero("cached_input_tokens");
        var turn = new TokenUsage(
            Math.Max(0, input - cached),
            cached,
            usage.GetInt64OrZero("cache_write_input_tokens"),
            usage.GetInt64OrZero("output_tokens") + usage.GetInt64OrZero("reasoning_output_tokens"));
        Usage = new TokenUsage(
            Usage.Input + turn.Input,
            Usage.CachedRead + turn.CachedRead,
            Usage.CacheWrite + turn.CacheWrite,
            Usage.Output + turn.Output);
    }

    private static AgentEvent Event(string kind, string text) => new(DateTimeOffset.UtcNow, kind, text);
}
