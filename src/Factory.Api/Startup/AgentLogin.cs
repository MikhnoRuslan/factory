using System.Diagnostics;
using Factory.AgentRunner.Agents;

namespace Factory.Api.Startup;

/// <summary>
/// <c>--login claude|codex</c> (<c>./factory.ps1 login</c>): signs the factory's own agent profile in to the
/// subscription, interactively, once (ADR-0004). It resolves the profile folders and commands from the same
/// configuration the agent worker uses, so the profile signed in is the profile the factory runs with.
/// </summary>
public static class AgentLogin
{
    public static async Task<int> RunAsync(FactoryOptions options, string agent)
    {
        var agents = new AgentOptions
        {
            ClaudeCommand = ExecutableResolver.Resolve(options.Claude.Command) ?? options.Claude.Command,
            ClaudeConfigDir = options.ResolveClaudeConfigDir(),
            CodexCommand = ExecutableResolver.Resolve(options.Codex.Command) ?? options.Codex.Command,
            CodexHome = options.ResolveCodexHome(),
        };

        var (command, arguments, environment, folder) = agent switch
        {
            "claude" => (agents.ClaudeCommand, Array.Empty<string>(), ClaudeCodeBackend.Environment(agents), agents.ClaudeConfigDir),
            "codex" => (agents.CodexCommand, new[] { "login" }, CodexBackend.Environment(agents), agents.CodexHome),
            _ => throw new ArgumentException($"Unknown agent '{agent}': use claude or codex.", nameof(agent)),
        };

        Directory.CreateDirectory(folder);
        Console.WriteLine(agent == "claude"
            ? $"Factory Claude Code profile: {folder}. Sign in with /login, then /exit."
            : $"Factory Codex home: {folder}.");

        // Interactive: the CLI talks to this console directly.
        var startInfo = new ProcessStartInfo(command) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }

        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}
