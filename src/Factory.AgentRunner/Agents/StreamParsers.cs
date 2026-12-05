using System.Globalization;
using System.Text.Json;
using Factory.Domain.Limits;

namespace Factory.AgentRunner.Agents;

/// <summary>Parses <c>claude -p --output-format stream-json --verbose</c>: one JSON object per line (PoC-1).</summary>
public sealed class ClaudeStreamParser(Action<AgentEvent>? onEvent = null)
{
    private readonly Dictionary<string, RateLimitWindow> _windows = new(StringComparer.Ordinal);

    public string? AuthSource { get; private set; }
    public string? Model { get; private set; }
    public string? SessionId { get; private set; }
    public RateLimitInfo? RateLimit => _windows.Count == 0 ? null : new RateLimitInfo([.. _windows.Values.OrderBy(w => w.Window, StringComparer.Ordinal)]);
    public string? ResultSubtype { get; private set; }
    public TokenUsage Usage { get; private set; } = TokenUsage.Zero;
    public decimal? CostUsd { get; private set; }
    public JsonElement? StructuredOutput { get; private set; }
    public bool ResultSeen { get; private set; }
    public bool IsError { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>What the error result says about the provider (T-037): its limit, an outage, a lost login, a cut-off answer.</summary>
    public ProviderErrorKind ErrorKind { get; private set; }

    public void OnLine(string line)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            Emit(AgentEventKind.Raw, line);
            return;
        }

        switch (root.GetStringOrNull("type"))
        {
            case "system" when root.GetStringOrNull("subtype") == "init":
                AuthSource = root.GetStringOrNull("apiKeySource");
                Model = root.GetStringOrNull("model");
                SessionId = root.GetStringOrNull("session_id");
                Emit(AgentEventKind.Init, $"model={Model} auth={AuthSource}");
                break;
            case "rate_limit_event" when root.TryGetProperty("rate_limit_info", out var info):
                ParseRateLimit(info);
                break;
            case "assistant" when root.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content):
                foreach (var item in content.EnumerateArray())
                {
                    switch (item.GetStringOrNull("type"))
                    {
                        case "tool_use":
                            Emit(AgentEventKind.Tool, ToolSummary(item));
                            break;
                        case "text":
                            Emit(AgentEventKind.Message, item.GetStringOrNull("text") ?? "");
                            break;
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
        ResultSubtype = root.GetStringOrNull("subtype");
        IsError = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
        if (IsError)
        {
            ErrorMessage = root.GetStringOrNull("result") ?? root.GetStringOrNull("subtype") ?? "error";
            ErrorKind = ProviderErrors.Classify(ErrorMessage, ResultSubtype);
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

        Emit(IsError ? AgentEventKind.Error : AgentEventKind.Result, IsError ? ErrorMessage! : root.GetStringOrNull("subtype") ?? "result");
    }

    /// <summary>The tool and its main argument (file, command, pattern), short enough for a log line.</summary>
    private static string ToolSummary(JsonElement tool)
    {
        var name = tool.GetStringOrNull("name") ?? "?";
        if (!tool.TryGetProperty("input", out var input))
        {
            return name;
        }

        var argument = input.GetStringOrNull("file_path") ?? input.GetStringOrNull("command") ?? input.GetStringOrNull("pattern") ?? input.GetStringOrNull("path");
        return argument is null ? name : $"{name}: {argument}";
    }

    /// <summary>
    /// A limit event names windows either in <c>unifiedWindows</c> (each with its own utilization, status and reset)
    /// or at the top level (<c>rateLimitType</c> with <c>utilization</c>). The latest reading of each window wins. A
    /// rejected window without a utilization is a full one: the factory must see the refusal (T-028).
    /// </summary>
    private void ParseRateLimit(JsonElement info)
    {
        var status = info.GetStringOrNull("status") ?? "unknown";
        if (info.TryGetProperty("unifiedWindows", out var windows) && windows.ValueKind == JsonValueKind.Object)
        {
            foreach (var window in windows.EnumerateObject())
            {
                var windowStatus = window.Value.GetStringOrNull("status") ?? status;
                if (Utilization(window.Value, windowStatus) is { } used)
                {
                    _windows[window.Name] = new RateLimitWindow(window.Name, used, windowStatus, ResetsAt(window.Value));
                }
            }
        }
        else if (Utilization(info, status) is { } used)
        {
            var type = info.GetStringOrNull("rateLimitType") ?? (status == "rejected" ? "unified" : null);
            if (type is not null)
            {
                _windows[type] = new RateLimitWindow(type, used, status, ResetsAt(info));
            }
        }
    }

    private static double? Utilization(JsonElement element, string status) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("utilization", out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : status == "rejected" ? 1.0 : null;

    private static DateTimeOffset? ResetsAt(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("resetsAt", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    private void Emit(AgentEventKind kind, string text) => onEvent?.Invoke(new AgentEvent(DateTimeOffset.UtcNow, kind, text));
}

/// <summary>Parses <c>codex exec --json</c> JSONL events; the final answer is read from the <c>-o</c> file (PoC-1).</summary>
public sealed class CodexStreamParser(Action<AgentEvent>? onEvent = null)
{
    public string? ThreadId { get; private set; }
    public TokenUsage Usage { get; private set; } = TokenUsage.Zero;
    public bool TurnCompleted { get; private set; }
    public bool Failed { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>
    /// What the error events say about the provider (T-037), by their text and type: the stream reports the end of
    /// Codex's credits or quota only this way (its windows are in the session file, <see cref="CodexRollout"/>). The
    /// first error that names a kind wins: the
    /// <c>turn.failed</c> after it may say less.
    /// </summary>
    public ProviderErrorKind ErrorKind { get; private set; }

    /// <summary>The type or code of the error, when the event gives one (<c>usage_limit_reached</c>, <c>insufficient_quota</c>).</summary>
    public string? ErrorType { get; private set; }

    public void OnLine(string line)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            Emit(AgentEventKind.Raw, line);
            return;
        }

        switch (root.GetStringOrNull("type"))
        {
            case "thread.started":
                ThreadId = root.GetStringOrNull("thread_id");
                Emit(AgentEventKind.Init, $"thread={ThreadId}");
                break;
            case "item.completed" when root.TryGetProperty("item", out var item):
                OnItemCompleted(item);
                break;
            case "turn.completed":
                TurnCompleted = true;
                if (root.TryGetProperty("usage", out var usage))
                {
                    AccumulateUsage(usage);
                }

                Emit(AgentEventKind.Result, "turn.completed");
                break;
            case "turn.failed":
                var error = root.TryGetProperty("error", out var failure) ? failure : default;
                OnError(error.GetStringOrNull("message") ?? "turn.failed", TypeOf(error) ?? TypeOf(root));
                break;
            case "error":
                OnError(root.GetStringOrNull("message") ?? "error", TypeOf(root) ?? (root.TryGetProperty("error", out var inner) ? TypeOf(inner) : null));
                break;
        }
    }

    private void OnError(string message, string? type)
    {
        Failed = true;
        ErrorType ??= type;
        if (ErrorKind == ProviderErrorKind.None)
        {
            // The message that named the kind is kept: it carries the reset time a later, vaguer error does not.
            ErrorKind = ProviderErrors.Classify(message, type);
            ErrorMessage = message;
        }

        Emit(AgentEventKind.Error, message);
    }

    /// <summary>An error's type or code: <c>type</c>, <c>code</c> or <c>codex_error_info</c> (a string, or an object named by its key).</summary>
    private static string? TypeOf(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = element.GetStringOrNull("type");
        var named = type is not null and not ("error" or "turn.failed") ? type : null;
        return named ?? element.GetStringOrNull("code") ?? element.GetStringOrNull("codex_error_info")
            ?? (element.TryGetProperty("codex_error_info", out var info) && info.ValueKind == JsonValueKind.Object
                ? info.EnumerateObject().Select(p => p.Name).FirstOrDefault()
                : null);
    }

    private void OnItemCompleted(JsonElement item)
    {
        switch (item.GetStringOrNull("type"))
        {
            case "agent_message":
                Emit(AgentEventKind.Message, item.GetStringOrNull("text") ?? "");
                break;
            case "command_execution":
                Emit(AgentEventKind.Tool, string.Create(CultureInfo.InvariantCulture, $"exec exit={item.GetInt64OrZero("exit_code")}: {item.GetStringOrNull("command")}"));
                break;
            case "file_change":
                var paths = item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", changes.EnumerateArray().Select(c => c.GetStringOrNull("path")))
                    : "";
                Emit(AgentEventKind.Tool, $"file_change: {paths}");
                break;
        }
    }

    private void AccumulateUsage(JsonElement usage)
    {
        // Cache reads and writes are parts of input_tokens, reasoning tokens are part of output_tokens: count each once.
        var input = usage.GetInt64OrZero("input_tokens");
        var cacheRead = usage.GetInt64OrZero("cached_input_tokens");
        var cacheWrite = usage.GetInt64OrZero("cache_write_input_tokens");
        Usage = Usage.Add(new TokenUsage(
            Math.Max(0, input - cacheRead - cacheWrite),
            cacheRead,
            cacheWrite,
            usage.GetInt64OrZero("output_tokens")));
    }

    private void Emit(AgentEventKind kind, string text) => onEvent?.Invoke(new AgentEvent(DateTimeOffset.UtcNow, kind, text));
}
