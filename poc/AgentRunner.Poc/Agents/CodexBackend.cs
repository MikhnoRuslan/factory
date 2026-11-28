using System.Text.Json;

namespace AgentRunner.Poc.Agents;

/// <summary>
/// Runs `codex exec` headless. Codex reads AGENTS.md from the working directory by itself.
/// The prompt goes through stdin ("-") so it never passes through cmd.exe quoting of the codex.cmd shim.
/// </summary>
public sealed class CodexBackend(string executable) : IAgentBackend
{
    public static string DefaultExecutable => OperatingSystem.IsWindows() ? "codex.cmd" : "codex";

    public string Name => "codex";

    public async Task<AgentResult> RunAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        var lastMessagePath = Path.ChangeExtension(request.LogPath, ".last.json");
        var arguments = new List<string>
        {
            "exec",
            "--json",
            "--output-schema", request.SchemaPath,
            "-o", lastMessagePath,
            "-m", request.Model,
            "-c", $"model_reasoning_effort={request.Effort}",
            "--sandbox", "workspace-write",
            "--ephemeral",
            "--skip-git-repo-check",
            "-C", request.WorkDir,
            "-",
        };

        var parser = new CodexStreamParser();
        await using (var log = new StreamWriter(request.LogPath))
        {
            var outcome = await ProcessRunner.RunAsync(
                new ProcessSpec(executable, arguments, request.WorkDir, request.Prompt, request.Timeout),
                line =>
                {
                    log.WriteLine(line);
                    parser.OnLine(line);
                },
                cancellationToken);

            var structured = ReadStructuredOutput(lastMessagePath);
            var runOutcome = outcome switch
            {
                { TimedOut: true } => RunOutcome.TimedOut,
                { Cancelled: true } => RunOutcome.Cancelled,
                _ when parser.Failed || outcome.ExitCode != 0 => RunOutcome.AgentError,
                _ when !parser.TurnCompleted || structured is null => RunOutcome.ProcessFailed,
                _ => RunOutcome.Succeeded,
            };

            var error = runOutcome == RunOutcome.Succeeded
                ? null
                : parser.ErrorMessage ?? (string.IsNullOrWhiteSpace(outcome.Stderr) ? "no structured output" : outcome.Stderr.Trim());

            return new AgentResult(
                runOutcome,
                outcome.ExitCode,
                outcome.Duration,
                structured,
                parser.Usage,
                RateLimit: null,
                AuthSource: null,
                Model: request.Model,
                EquivalentCostUsd: null,
                parser.Events,
                error);
        }
    }

    private static JsonElement? ReadStructuredOutput(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
