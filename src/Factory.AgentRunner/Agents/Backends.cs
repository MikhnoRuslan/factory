using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain.Pipeline;

namespace Factory.AgentRunner.Agents;

/// <summary>How the factory runs the agent CLIs; the host fills it from the <c>Factory</c> configuration section.</summary>
public sealed record AgentOptions
{
    public string ClaudeCommand { get; init; } = "claude";

    /// <summary>The factory's own Claude Code profile (<c>CLAUDE_CONFIG_DIR</c>), logged in once (ADR-0004).</summary>
    public required string ClaudeConfigDir { get; init; }

    public string CodexCommand { get; init; } = OperatingSystem.IsWindows() ? "codex.cmd" : "codex";

    /// <summary>The factory's own Codex home (<c>CODEX_HOME</c>): its auth, no user config or global AGENTS.md.</summary>
    public required string CodexHome { get; init; }

    /// <summary>Short model names from profiles mapped to CLI model ids, on top of <see cref="ModelNames"/> defaults.</summary>
    public IReadOnlyDictionary<string, string> Models { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Model names as profiles write them (<c>opus-5.5</c>, <c>gpt-6.2-sol</c>) and as the CLIs take them. Claude family
/// names become <c>claude-opus-5-5</c>; other names pass through; configuration overrides both.
/// </summary>
public static partial class ModelNames
{
    public static string ToCli(string model, IReadOnlyDictionary<string, string>? overrides = null)
    {
        if (overrides is not null && overrides.TryGetValue(model, out var mapped))
        {
            return mapped;
        }

        var claude = ClaudeShortName().Match(model);
        return claude.Success
            ? $"claude-{claude.Groups[1].Value}-{claude.Groups[2].Value}-{claude.Groups[3].Value}"
            : model;
    }

    [GeneratedRegex("^(opus|sonnet|haiku|fable)-([0-9]+)\\.([0-9]+)$")]
    private static partial Regex ClaudeShortName();
}

/// <summary>
/// Claude Code headless (PoC-1): <c>claude -p --output-format stream-json</c>, the task through stdin, the result
/// schema through <c>--json-schema</c>. The factory's own profile and the flags keep the user's MCP servers, plugins,
/// skills, settings, global CLAUDE.md and auto memory out; project rules come through
/// <c>--append-system-prompt-file AGENTS.md</c>, since <c>-p</c> does not read AGENTS.md itself.
/// </summary>
public sealed class ClaudeCodeBackend(AgentOptions options) : IAgentBackend
{
    private const string ReadTools = "Read,Glob,Grep";
    private const string WriteTools = "Read,Glob,Grep,Edit,Write,Bash";

    public Executor Executor => Executor.Claude;

    public static IReadOnlyList<string> Arguments(AgentRequest request, AgentOptions options)
    {
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--model", ModelNames.ToCli(request.Model, options.Models),
            "--permission-mode", request.Access == AgentAccess.Write ? "acceptEdits" : "default",
            // --tools limits what exists; --allowedTools only pre-approves. A project's own settings cannot add Edit
            // or Bash to a step that must only read.
            "--tools", request.Access == AgentAccess.Write ? WriteTools : ReadTools,
            "--allowedTools", request.Access == AgentAccess.Write ? WriteTools : ReadTools,
            "--no-session-persistence",
            "--setting-sources", "project",
            "--strict-mcp-config",
            "--mcp-config", """{"mcpServers":{}}""",
            "--disable-slash-commands",
            "--json-schema", request.SchemaJson,
        };
        if (request.Effort is not null)
        {
            arguments.AddRange(["--effort", request.Effort]);
        }

        if (request.RulesFilePath is not null && File.Exists(request.RulesFilePath))
        {
            arguments.AddRange(["--append-system-prompt-file", request.RulesFilePath]);
        }

        return arguments;
    }

    public static IReadOnlyDictionary<string, string?> Environment(AgentOptions options) => AgentEnvironment.Clean(new Dictionary<string, string?>
    {
        ["CLAUDE_CONFIG_DIR"] = options.ClaudeConfigDir,
        // Project memory is the factory's (ADR-0018); the CLI's own memory stays off.
        ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1",
        ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
    });

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<AgentEvent> onEvent, CancellationToken cancellationToken)
    {
        var parser = new ClaudeStreamParser(onEvent);
        ProcessOutcome outcome;
        await using (var raw = RawLog.Open(request.RawLogPath))
        {
            outcome = await ProcessRunner.RunAsync(
                new ProcessSpec(options.ClaudeCommand, Arguments(request, options), request.WorkDir, request.Prompt, request.Timeout, Environment(options)),
                line =>
                {
                    raw.WriteLine(line);
                    parser.OnLine(line);
                },
                cancellationToken);
        }

        // Claude gave up on producing an answer in the schema: the factory's own schema rerun handles that.
        var schemaExhausted = parser.ResultSubtype == "error_max_structured_output_retries";
        var result = outcome switch
        {
            { TimedOut: true } => RunOutcome.TimedOut,
            { Cancelled: true } => RunOutcome.Cancelled,
            _ when !parser.ResultSeen => RunOutcome.ProcessFailed,
            _ when schemaExhausted => RunOutcome.Succeeded,
            _ when parser.IsError || outcome.ExitCode != 0 => RunOutcome.AgentError,
            _ => RunOutcome.Succeeded,
        };

        return new AgentResult(
            result,
            outcome.ExitCode,
            outcome.Duration,
            schemaExhausted ? null : parser.StructuredOutput,
            parser.Usage,
            parser.RateLimit,
            parser.SessionId,
            parser.Model,
            parser.CostUsd,
            result == RunOutcome.Succeeded ? null : parser.ErrorMessage ?? RawLog.Excerpt(outcome.Stderr) ?? result.ToString());
    }
}

/// <summary>
/// Codex headless (PoC-1): <c>codex exec --json</c>, the task through stdin (<c>-</c>, which also avoids cmd quoting
/// in the <c>codex.cmd</c> shim), the result schema through <c>--output-schema</c> and the answer from <c>-o</c>.
/// The factory's own <c>CODEX_HOME</c> plus <c>--ignore-user-config</c> keep the user's config, rules and global
/// AGENTS.md out; Codex reads the project's AGENTS.md from the worktree itself.
/// </summary>
public sealed class CodexBackend(AgentOptions options) : IAgentBackend
{
    public Executor Executor => Executor.Codex;

    public static IReadOnlyList<string> Arguments(AgentRequest request, AgentOptions options, string schemaPath, string answerPath)
    {
        var arguments = new List<string>
        {
            "exec",
            "--json",
            "--output-schema", schemaPath,
            "-o", answerPath,
            "-m", ModelNames.ToCli(request.Model, options.Models),
            "--sandbox", request.Access == AgentAccess.Write ? "workspace-write" : "read-only",
            "--ephemeral",
            "--ignore-user-config",
            "--ignore-rules",
            "--skip-git-repo-check",
            "-C", request.WorkDir,
        };
        if (request.Effort is not null)
        {
            arguments.AddRange(["-c", $"model_reasoning_effort={request.Effort}"]);
        }

        // On Windows the default sandbox leaves the workspace read-only; writing needs the elevated sandbox (set up
        // once per machine by Codex). The user's config.toml usually says so, but the factory ignores that file.
        if (OperatingSystem.IsWindows())
        {
            arguments.AddRange(["-c", "windows.sandbox=elevated"]);
        }

        arguments.Add("-");
        return arguments;
    }

    public static IReadOnlyDictionary<string, string?> Environment(AgentOptions options) =>
        AgentEnvironment.Clean(new Dictionary<string, string?> { ["CODEX_HOME"] = options.CodexHome });

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<AgentEvent> onEvent, CancellationToken cancellationToken)
    {
        // The schema and the answer live next to the raw log, outside the worktree, so they never end up in a commit.
        var schemaPath = Path.ChangeExtension(request.RawLogPath, ".schema.json");
        var answerPath = Path.ChangeExtension(request.RawLogPath, ".answer.json");
        Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
        await File.WriteAllTextAsync(schemaPath, request.SchemaJson, cancellationToken);
        File.Delete(answerPath);

        var parser = new CodexStreamParser(onEvent);
        ProcessOutcome outcome;
        await using (var raw = RawLog.Open(request.RawLogPath))
        {
            outcome = await ProcessRunner.RunAsync(
                new ProcessSpec(options.CodexCommand, Arguments(request, options, schemaPath, answerPath), request.WorkDir, request.Prompt, request.Timeout, Environment(options)),
                line =>
                {
                    raw.WriteLine(line);
                    parser.OnLine(line);
                },
                cancellationToken);
        }

        var answer = ReadAnswer(answerPath);
        var result = outcome switch
        {
            { TimedOut: true } => RunOutcome.TimedOut,
            { Cancelled: true } => RunOutcome.Cancelled,
            _ when parser.Failed => RunOutcome.AgentError,
            _ when !parser.TurnCompleted => RunOutcome.ProcessFailed,
            _ when outcome.ExitCode != 0 => RunOutcome.AgentError,
            _ => RunOutcome.Succeeded,
        };

        return new AgentResult(
            result,
            outcome.ExitCode,
            outcome.Duration,
            answer,
            parser.Usage,
            RateLimit: null,
            parser.ThreadId,
            ModelNames.ToCli(request.Model, options.Models),
            EquivalentCostUsd: null,
            result == RunOutcome.Succeeded ? null : parser.ErrorMessage ?? RawLog.Excerpt(outcome.Stderr) ?? result.ToString());
    }

    private static JsonElement? ReadAnswer(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The environment of an agent CLI: the factory's own profile and nothing personal. Credentials and provider switches
/// the factory process may have inherited (an API key in the user's shell) would make the CLI use them instead of the
/// factory profile's subscription; they are removed. The factory's own configuration (its SCM tokens, the database
/// connection string) and SCM tokens of the user's shell are removed too: an agent's shell command must not reach
/// them. Build servers are told not to outlive the step.
/// </summary>
public static class AgentEnvironment
{
    public static readonly string[] Removed =
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_OAUTH_TOKEN",
        "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY",
        "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY",
        "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN",
    ];

    /// <summary>Prefixes of the factory's configuration in environment variables (<c>Factory__Scm__GitHub__Token</c>).</summary>
    public static readonly string[] RemovedPrefixes = ["Factory__", "ConnectionStrings__"];

    public static IReadOnlyDictionary<string, string?> Clean(Dictionary<string, string?> variables)
    {
        foreach (var name in Removed)
        {
            variables[name] = null;
        }

        foreach (var name in System.Environment.GetEnvironmentVariables().Keys.OfType<string>())
        {
            if (RemovedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                variables[name] = null;
            }
        }

        variables["MSBUILDDISABLENODEREUSE"] = "1";
        variables["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        return variables;
    }
}

/// <summary>The raw CLI stream, gzip-compressed next to the factory's data (ADR-0002: the database keeps condensed lines).</summary>
internal sealed class RawLog : IAsyncDisposable
{
    private readonly StreamWriter _writer;

    private RawLog(StreamWriter writer) => _writer = writer;

    public static RawLog Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        return new RawLog(new StreamWriter(new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest)));
    }

    public static string? Excerpt(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim().Length > 2000 ? text.Trim()[..2000] : text.Trim();

    public void WriteLine(string line)
    {
        // Called from the stdout reader only; one line at a time.
        _writer.WriteLine(line);
    }

    public ValueTask DisposeAsync() => _writer.DisposeAsync();
}
