using Factory.AgentRunner.Agents;
using Factory.Workspace;

namespace Factory.AgentRunner.Tests;

/// <summary>
/// Real Claude Code and Codex on a throwaway repository (T-007: a Claude step and a Codex step pass). They spend
/// subscription limits, so they run only with <c>FACTORY_LIVE_AGENTS=1</c>, after <c>./factory.ps1 login</c> signed in
/// the factory's own profiles. The rule in AGENTS.md proves project rules reach the agent; the profile folders prove
/// the user's personal settings stay out.
/// </summary>
public sealed class LiveAgentTests
{
    private const string Schema = """
        {"type":"object","additionalProperties":false,"required":["status","summary","rules_marker"],
         "properties":{"status":{"enum":["done","failed"]},"summary":{"type":"string"},"rules_marker":{"type":"string"}}}
        """;

    private const string Task = """
        Calc.cs has a bug: Add subtracts. Fix it so Add returns the sum. Change nothing else.
        Answer with status, a one-line summary, and rules_marker as the project rules say.
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string DataDirectory => Environment.GetEnvironmentVariable("Factory__DataDirectory")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarkFactory");

    private static AgentOptions Options => new()
    {
        ClaudeCommand = OperatingSystem.IsWindows() ? "claude.exe" : "claude",
        ClaudeConfigDir = Path.Combine(DataDirectory, "claude"),
        CodexHome = Path.Combine(DataDirectory, "codex"),
    };

    [Fact]
    public async Task Claude_step_fixes_the_bug_and_follows_the_project_rules()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_LIVE_AGENTS") == "1", "Set FACTORY_LIVE_AGENTS=1 to run real agents.");
        await RunAsync(new ClaudeCodeBackend(Options), "sonnet-5.5", "low");
    }

    [Fact]
    public async Task Codex_step_fixes_the_bug_and_follows_the_project_rules()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_LIVE_AGENTS") == "1", "Set FACTORY_LIVE_AGENTS=1 to run real agents.");
        await RunAsync(new CodexBackend(Options), "gpt-6.2-sol", "low");
    }

    [Theory]
    [InlineData("claude", "sonnet-5.5")]
    [InlineData("codex", "gpt-6.2-sol")]
    public async Task Planning_answer_matches_the_factorys_schema(string agent, string model)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_LIVE_AGENTS") == "1", "Set FACTORY_LIVE_AGENTS=1 to run real agents.");
        IAgentBackend backend = agent == "claude" ? new ClaudeCodeBackend(Options) : new CodexBackend(Options);
        var root = Path.Combine(Path.GetTempPath(), "factory-live-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".factory-run", "context"));
        await File.WriteAllTextAsync(Path.Combine(repo, "Calc.cs"), "public static class Calc\n{\n    public static int Add(int a, int b) => a - b;\n}\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(repo, ".factory-run", "context", "task.md"), "# Fix Add\n\nCalc.Add subtracts; it must add.\n", Ct);
        var schema = Steps.StepContracts.Schema(Domain.Pipeline.StepRef.Planning);
        var prompt = Steps.StepContracts.BasePrompt(Domain.Pipeline.StepRef.Planning)
            + "\n\n## Files for this step\n\n- `.factory-run/context/task.md`: the task.\n\nAnswer with JSON that matches the schema you were given.";

        var result = await backend.RunAsync(
            new AgentRequest(repo, prompt, model, "low", schema, AgentAccess.ReadOnly, null, TimeSpan.FromMinutes(5), Path.Combine(root, "raw.jsonl.gz")),
            _ => { },
            Ct);

        Assert.True(result.Outcome == RunOutcome.Succeeded, $"{result.Outcome}: {result.Error}");
        Assert.True(Json.Schema.JsonSchema.FromText(schema).Evaluate(result.StructuredOutput!.Value).IsValid, result.StructuredOutput.Value.GetRawText());
        Assert.Contains("Calc.cs", result.StructuredOutput.Value.GetProperty("files").GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>The step's skill is loaded natively (T-033) and, for Codex, cleaned out of the worktree afterwards.</summary>
    [Theory]
    [InlineData("claude", "sonnet-5.5")]
    [InlineData("codex", "gpt-6.2-sol")]
    public async Task Step_skill_is_loaded_for_the_session_only(string agent, string model)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_LIVE_AGENTS") == "1", "Set FACTORY_LIVE_AGENTS=1 to run real agents.");
        IAgentBackend backend = agent == "claude" ? new ClaudeCodeBackend(Options) : new CodexBackend(Options);
        var root = Path.Combine(Path.GetTempPath(), "factory-live-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        await new GitRunner().RunAsync(repo, ["init", "--quiet"], Ct);
        SkillPackage skill = new("secret-word", new Dictionary<string, string>
        {
            ["SKILL.md"] = "---\nname: secret-word\ndescription: Gives the secret word of this project. Use when asked for the secret word.\n---\n\nThe secret word is `CORMORANT-5521`.\n",
        });
        const string schema = """{"type":"object","properties":{"word":{"type":"string"}},"required":["word"],"additionalProperties":false}""";

        var result = await backend.RunAsync(
            new AgentRequest(repo, "Use the `secret-word` skill of this step and answer with the secret word in `word`.", model, "low", schema,
                AgentAccess.ReadOnly, null, TimeSpan.FromMinutes(5), Path.Combine(root, "raw.jsonl.gz"), [skill]),
            _ => { },
            Ct);

        Assert.True(result.Outcome == RunOutcome.Succeeded, $"{result.Outcome}: {result.Error}");
        Assert.Equal("CORMORANT-5521", result.StructuredOutput!.Value.GetProperty("word").GetString());
        Assert.False(Directory.Exists(Path.Combine(repo, ".agents")));
    }

    private static async Task RunAsync(IAgentBackend backend, string model, string effort)
    {
        var root = Path.Combine(Path.GetTempPath(), "factory-live-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        var git = new GitRunner();
        await git.RunAsync(repo, ["init", "--quiet"], Ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "Calc.cs"), "public static class Calc\n{\n    public static int Add(int a, int b) => a - b;\n}\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "AGENTS.md"), "# Rules\n\nThe field `rules_marker` of every answer must be `AGENTS-OK-7731`.\n", Ct);

        var events = new List<AgentEvent>();
        var result = await backend.RunAsync(
            new AgentRequest(repo, Task, model, effort, Schema, AgentAccess.Write, Path.Combine(repo, "AGENTS.md"), TimeSpan.FromMinutes(5),
                Path.Combine(root, "raw.jsonl.gz")),
            events.Add,
            Ct);

        Assert.True(result.Outcome == RunOutcome.Succeeded, $"{result.Outcome}: {result.Error}");
        Assert.Equal("AGENTS-OK-7731", result.StructuredOutput!.Value.GetProperty("rules_marker").GetString());
        Assert.Contains("a + b", await File.ReadAllTextAsync(Path.Combine(repo, "Calc.cs"), Ct), StringComparison.Ordinal);
        Assert.True(result.Usage.Total > 0);
        Assert.NotEmpty(events);
    }
}
