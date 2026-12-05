using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain.Pipeline;
using Factory.Domain.Variables;
using Factory.Workspace;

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

    /// <summary>
    /// The CLI loads the user's own <c>~/.claude/CLAUDE.md</c> and rules even with the factory's profile and no user
    /// settings: personal instructions reached every step (eval run 3: "communicate in Russian" made most answers
    /// Russian). They are excluded, and the answers are in English, the language of the prompts and the reviewers.
    /// </summary>
    public static string Settings(string? home = null)
    {
        var user = (home ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)).Replace('\\', '/').TrimEnd('/');
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["language"] = "English",
            ["claudeMdExcludes"] = new[] { $"{user}/.claude/CLAUDE.md", $"{user}/.claude/rules/**" },
        });
    }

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
            "--tools", Tools(request),
            "--allowedTools", Tools(request),
            "--no-session-persistence",
            "--setting-sources", "project",
            "--settings", Settings(),
            "--strict-mcp-config",
            "--mcp-config", """{"mcpServers":{}}""",
            "--json-schema", request.SchemaJson,
        };

        // A step with skills gets them as a plugin of this session only, and the Skill tool to use them (T-033).
        // Without skills nothing loads: slash commands and skills stay off.
        if (request.Skills is { Count: > 0 })
        {
            arguments.AddRange(["--plugin-dir", Path.Combine(request.WorkDir, Workspace.WorkspaceManager.RunFolder, "plugin")]);
        }
        else
        {
            arguments.Add("--disable-slash-commands");
        }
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

    private static string Tools(AgentRequest request) =>
        (request.Access == AgentAccess.Write ? WriteTools : ReadTools) + (request.Skills is { Count: > 0 } ? ",Skill" : "");

    public static IReadOnlyDictionary<string, string?> Environment(AgentOptions options) => AgentEnvironment.Clean(new Dictionary<string, string?>
    {
        ["CLAUDE_CONFIG_DIR"] = options.ClaudeConfigDir,
        // Project memory is the factory's (ADR-0018); the CLI's own memory stays off.
        ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1",
        ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
    });

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<AgentEvent> onEvent, CancellationToken cancellationToken)
    {
        if (request.Skills is { Count: > 0 } skills)
        {
            StepSkills.WriteClaudePlugin(request.WorkDir, skills);
        }

        var parser = new ClaudeStreamParser(onEvent);
        ProcessOutcome outcome;
        await using (var raw = RawLog.Open(request.RawLogPath))
        {
            outcome = await ProcessRunner.RunAsync(
                new ProcessSpec(options.ClaudeCommand, Arguments(request, options), request.WorkDir, request.Prompt, request.Timeout,
                    AgentEnvironment.With(Environment(options), request.Variables), request.IdleTimeout),
                line =>
                {
                    // A secret the session was given stays out of the raw log and the live log (T-045).
                    line = ProjectVariables.Mask(line, request.Secrets);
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
            { Stalled: true } => RunOutcome.Stalled,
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
            result == RunOutcome.Succeeded ? null : StalledError(outcome, request, onEvent) ?? parser.ErrorMessage ?? RawLog.Excerpt(outcome.Stderr) ?? result.ToString(),
            result is RunOutcome.AgentError or RunOutcome.ProcessFailed ? parser.ErrorKind : Domain.Limits.ProviderErrorKind.None);
    }

    /// <summary>The error of a session killed as stalled, also told in the step's log (T-037); null for any other end.</summary>
    internal static string? StalledError(ProcessOutcome outcome, AgentRequest request, Action<AgentEvent> onEvent)
    {
        if (!outcome.Stalled || request.IdleTimeout is not { } quiet)
        {
            return null;
        }

        var error = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"the session wrote nothing for {quiet.TotalMinutes:0.#} min and was stopped as stalled");
        onEvent(new AgentEvent(DateTimeOffset.UtcNow, AgentEventKind.Error, error));
        return error;
    }
}

/// <summary>
/// Codex headless (PoC-1): <c>codex exec --json</c>, the task through stdin (<c>-</c>, which also avoids cmd quoting
/// in the <c>codex.cmd</c> shim), the result schema through <c>--output-schema</c> and the answer from <c>-o</c>.
/// The factory's own <c>CODEX_HOME</c> plus <c>--ignore-user-config</c> keep the user's config, rules and global
/// AGENTS.md out; Codex reads the project's AGENTS.md from the worktree itself. The session is not ephemeral: its
/// limits are only in the session file, which <see cref="CodexRollout"/> reads and removes.
/// </summary>
public sealed class CodexBackend(AgentOptions options) : IAgentBackend
{
    public Executor Executor => Executor.Codex;

    public static IReadOnlyList<string> Arguments(AgentRequest request, AgentOptions options, string schemaPath, string answerPath) =>
        Arguments(request, options, schemaPath, answerPath, StepSkills.PersonalCodexSkills());

    /// <param name="personalSkills">The user's own skills, turned off one by one: Codex always reads <c>~/.agents/skills</c>.</param>
    public static IReadOnlyList<string> Arguments(AgentRequest request, AgentOptions options, string schemaPath, string answerPath, IReadOnlyList<string> personalSkills)
    {
        var arguments = new List<string>
        {
            "exec",
            "--json",
            "--output-schema", schemaPath,
            "-o", answerPath,
            "-m", ModelNames.ToCli(request.Model, options.Models),
            "--sandbox", request.Access == AgentAccess.Write ? "workspace-write" : "read-only",
            "--ignore-user-config",
            "--ignore-rules",
            "--skip-git-repo-check",
            "-C", request.WorkDir,

            // Only the step's own skills (T-033): none of Codex's bundled skills, plugins or the user's skills.
            "-c", "skills.bundled.enabled=false",
            "--disable", "plugins",

            // Project memory is the factory's (ADR-0018): Codex's own memories stay off.
            "--disable", "memories",
        };
        if (DisabledSkills(personalSkills) is { } disabled)
        {
            arguments.AddRange(["-c", disabled]);
        }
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
        var skillFolders = new List<string>();
        string? rulesOverride = null;
        try
        {
            if (request.Skills is { Count: > 0 } skills)
            {
                StepSkills.WriteCodexSkills(request.WorkDir, skills, skillFolders);
            }

            // Rules the factory stores (T-036) replace the worktree's AGENTS.md for this session only.
            if (request.RulesOutsideRepo && request.RulesFilePath is { } rules && File.Exists(rules))
            {
                rulesOverride = await AgentRules.WriteCodexOverrideAsync(request.WorkDir, rules, cancellationToken);
            }

            await using var raw = RawLog.Open(request.RawLogPath);
            outcome = await ProcessRunner.RunAsync(
                new ProcessSpec(options.CodexCommand, Arguments(request, options, schemaPath, answerPath), request.WorkDir, request.Prompt, request.Timeout,
                    AgentEnvironment.With(Environment(options), request.Variables), request.IdleTimeout),
                line =>
                {
                    line = ProjectVariables.Mask(line, request.Secrets);
                    raw.WriteLine(line);
                    parser.OnLine(line);
                },
                cancellationToken);
        }
        finally
        {
            StepSkills.RemoveCodexSkills(request.WorkDir, skillFolders);
            if (rulesOverride is not null)
            {
                File.Delete(rulesOverride);
            }
        }


        var answer = ReadAnswer(answerPath);
        var rateLimit = CodexRollout.TakeRateLimit(options.CodexHome, parser.ThreadId);
        var result = outcome switch
        {
            { TimedOut: true } => RunOutcome.TimedOut,
            { Stalled: true } => RunOutcome.Stalled,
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
            rateLimit,
            parser.ThreadId,
            ModelNames.ToCli(request.Model, options.Models),
            EquivalentCostUsd: null,
            result == RunOutcome.Succeeded ? null
                : ClaudeCodeBackend.StalledError(outcome, request, onEvent) ?? parser.ErrorMessage ?? RawLog.Excerpt(outcome.Stderr) ?? result.ToString(),
            result is RunOutcome.AgentError or RunOutcome.ProcessFailed ? parser.ErrorKind : Domain.Limits.ProviderErrorKind.None);
    }

    /// <summary>
    /// <c>skills.config=[{path='...',enabled=false},...]</c> for the user's skills. TOML literal strings (single quotes):
    /// on Windows Codex starts through a <c>.cmd</c> shim that refuses double quotes. A path a literal string cannot
    /// hold is left out.
    /// </summary>
    public static string? DisabledSkills(IReadOnlyList<string> skills)
    {
        var entries = skills
            .Select(path => path.Replace('\\', '/'))
            .Where(path => path.IndexOfAny(['\'', '"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n']) < 0)
            .Select(path => $"{{path='{path}',enabled=false}}")
            .ToList();
        return entries.Count == 0 ? null : $"skills.config=[{string.Join(',', entries)}]";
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
/// factory profile's subscription; they are removed, and so are the factory's own secrets
/// (<see cref="FactorySecrets"/>). Build servers are told not to outlive the step.
/// </summary>
public static class AgentEnvironment
{
    public static readonly string[] Removed =
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_OAUTH_TOKEN",
        "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY",
        "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY",
    ];

    public static IReadOnlyDictionary<string, string?> Clean(Dictionary<string, string?> variables)
    {
        foreach (var name in Removed)
        {
            variables[name] = null;
        }

        FactorySecrets.Remove(variables);
        variables["MSBUILDDISABLENODEREUSE"] = "1";
        variables["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        return variables;
    }

    /// <summary>
    /// The CLI's environment plus the project's variables open to agents (T-045): the commands the agent runs (tests)
    /// inherit them. Reserved names never reach here, so they cannot replace the CLI's own settings.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> With(IReadOnlyDictionary<string, string?> environment, IReadOnlyDictionary<string, string>? variables)
    {
        if (variables is null || variables.Count == 0)
        {
            return environment;
        }

        var merged = new Dictionary<string, string?>(environment);
        foreach (var (name, value) in variables)
        {
            merged[name] = value;
        }

        return merged;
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
