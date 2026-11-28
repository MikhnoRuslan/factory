using AgentRunner.Poc.Agents;

namespace AgentRunner.Poc.Tests;

// Lines are trimmed copies of a real `codex exec --json` run (codex-cli 0.172.0).
public class CodexStreamParserTests
{
    [Fact]
    public void Parses_thread_items_and_usage_with_cached_tokens_as_subset_of_input()
    {
        var parser = Feed(
            """{"type":"thread.started","thread_id":"th-1"}""",
            """{"type":"turn.started"}""",
            """{"type":"item.completed","item":{"id":"item_1","type":"command_execution","command":"rg --files","aggregated_output":"Calc.cs\n","exit_code":0,"status":"completed"}}""",
            """{"type":"item.completed","item":{"id":"item_3","type":"file_change","changes":[{"path":"C:\\repo\\Calc.cs","kind":"update"}],"status":"completed"}}""",
            """{"type":"item.completed","item":{"id":"item_9","type":"agent_message","text":"{\"status\":\"done\"}"}}""",
            """{"type":"turn.completed","usage":{"input_tokens":147333,"cached_input_tokens":127360,"cache_write_input_tokens":0,"output_tokens":425,"reasoning_output_tokens":10}}""");

        Assert.Equal("th-1", parser.ThreadId);
        Assert.True(parser.TurnCompleted);
        Assert.False(parser.Failed);
        Assert.Equal(new TokenUsage(19973, 127360, 0, 435), parser.Usage);
        Assert.Contains(parser.Events, e => e.Kind == "tool" && e.Text.StartsWith("file_change"));
    }

    [Fact]
    public void Turn_failed_is_reported()
    {
        var parser = Feed("""{"type":"turn.failed","error":{"message":"usage limit reached"}}""");

        Assert.True(parser.Failed);
        Assert.Equal("usage limit reached", parser.ErrorMessage);
    }

    private static CodexStreamParser Feed(params string[] lines)
    {
        var parser = new CodexStreamParser();
        foreach (var line in lines)
        {
            parser.OnLine(line);
        }

        return parser;
    }
}
