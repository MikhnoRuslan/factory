using AgentRunner.Poc.Agents;

namespace AgentRunner.Poc.Tests;

// Lines are trimmed copies of a real `claude -p --output-format stream-json --verbose` run (Claude Code 2.1.332).
public class ClaudeStreamParserTests
{
    private const string Init =
        """{"type":"system","subtype":"init","cwd":"C:\\repo","session_id":"s1","model":"claude-sonnet-5-5","apiKeySource":"none","tools":["Read"]}""";

    private const string RateLimit =
        """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.06,"status":"allowed"},"seven_day":{"utilization":0.18,"status":"allowed"}}},"session_id":"s1"}""";

    private const string ToolUse =
        """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Edit","input":{}}]},"session_id":"s1"}""";

    private const string Result =
        """{"type":"result","subtype":"success","is_error":false,"total_cost_usd":0.1922,"usage":{"input_tokens":8,"cache_creation_input_tokens":43507,"cache_read_input_tokens":125538,"output_tokens":578},"result":"{}","structured_output":{"status":"done","summary":"Fixed","files_changed":["Calc.cs"],"rules_marker":"AGENTS-OK-7731"}}""";

    [Fact]
    public void Parses_auth_model_rate_limit_usage_and_structured_output()
    {
        var parser = Feed(Init, RateLimit, ToolUse, Result);

        Assert.Equal("none", parser.AuthSource);
        Assert.Equal("claude-sonnet-5-5", parser.Model);
        Assert.Equal(0.06, parser.RateLimit!.FiveHourUtilization);
        Assert.Equal(0.18, parser.RateLimit.SevenDayUtilization);
        Assert.Equal(new TokenUsage(8, 125538, 43507, 578), parser.Usage);
        Assert.Equal(0.1922m, parser.CostUsd);
        Assert.True(parser.ResultSeen);
        Assert.False(parser.IsError);
        Assert.Equal("AGENTS-OK-7731", parser.StructuredOutput!.Value.GetProperty("rules_marker").GetString());
        Assert.Contains(parser.Events, e => e is { Kind: "tool", Text: "Edit" });
    }

    [Fact]
    public void Error_result_is_reported()
    {
        var parser = Feed("""{"type":"result","subtype":"error_during_execution","is_error":true,"result":"boom"}""");

        Assert.True(parser.IsError);
        Assert.Equal("boom", parser.ErrorMessage);
        Assert.Null(parser.StructuredOutput);
    }

    [Fact]
    public void Non_json_line_does_not_throw()
    {
        var parser = Feed("not json at all", Init);

        Assert.Equal("none", parser.AuthSource);
        Assert.Contains(parser.Events, e => e.Kind == "raw");
    }

    private static ClaudeStreamParser Feed(params string[] lines)
    {
        var parser = new ClaudeStreamParser();
        foreach (var line in lines)
        {
            parser.OnLine(line);
        }

        return parser;
    }
}
