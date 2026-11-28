namespace AgentRunner.Poc.Agents;

/// <summary>
/// Runs Claude Code headless. Findings baked in:
/// - rules are injected with --append-system-prompt-file (AGENTS.md is not picked up by discovery in -p);
/// - MCP servers and user/local settings are cut off; the user-level CLAUDE.md still loads unless a
///   dedicated CLAUDE_CONFIG_DIR (a separate logged-in factory profile) is used.
/// </summary>
public sealed class ClaudeCodeBackend(string executable = "claude", string? configDir = null) : IAgentBackend
{
    private const string AllowedTools = "Read,Edit,Write,Glob,Grep";

    public string Name => "claude-code";

    public async Task<AgentResult> RunAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        var schema = await File.ReadAllTextAsync(request.SchemaPath, cancellationToken);
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--model", request.Model,
            "--effort", request.Effort,
            "--permission-mode", "acceptEdits",
            "--allowedTools", AllowedTools,
            "--no-session-persistence",
            "--setting-sources", "project",
            "--strict-mcp-config",
            "--mcp-config", """{"mcpServers":{}}""",
            "--json-schema", schema,
        };
        if (request.RulesFilePath is not null && File.Exists(request.RulesFilePath))
        {
            arguments.Add("--append-system-prompt-file");
            arguments.Add(request.RulesFilePath);
        }

        var environment = configDir is null
            ? null
            : new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = configDir };

        var parser = new ClaudeStreamParser();
        await using var log = new StreamWriter(request.LogPath);
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(executable, arguments, request.WorkDir, request.Prompt, request.Timeout, environment),
            line =>
            {
                log.WriteLine(line);
                parser.OnLine(line);
            },
            cancellationToken);

        var runOutcome = outcome switch
        {
            { TimedOut: true } => RunOutcome.TimedOut,
            { Cancelled: true } => RunOutcome.Cancelled,
            _ when !parser.ResultSeen => RunOutcome.ProcessFailed,
            _ when parser.IsError || outcome.ExitCode != 0 => RunOutcome.AgentError,
            _ => RunOutcome.Succeeded,
        };

        var error = runOutcome == RunOutcome.Succeeded
            ? null
            : parser.ErrorMessage ?? Truncate(outcome.Stderr);

        return new AgentResult(
            runOutcome,
            outcome.ExitCode,
            outcome.Duration,
            parser.StructuredOutput,
            parser.Usage,
            parser.RateLimit,
            parser.AuthSource,
            parser.Model,
            parser.CostUsd,
            parser.Events,
            error);
    }

    private static string? Truncate(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length > 2000 ? text[..2000] : text;
}
