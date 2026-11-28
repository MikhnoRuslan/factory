using System.Text.RegularExpressions;

namespace Factory.Api.Startup;

public enum CheckSeverity
{
    Ok,

    /// <summary>The factory starts, but a feature that needs this will fail later.</summary>
    Warning,

    /// <summary>The factory does not start.</summary>
    Error,
}

public sealed record CheckResult(string Name, CheckSeverity Severity, string Message);

/// <summary>
/// Checks what the factory needs on this machine before it serves anything, and reports every problem at once with
/// what to do about it.
/// </summary>
/// <param name="readOnly">For <c>check</c>: report only, create and write nothing.</param>
public sealed partial class EnvironmentCheck(IToolProbe probe, FactoryOptions options, bool readOnly = false)
{
    public async Task<IReadOnlyList<CheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        var checks = await Task.WhenAll(
            CheckToolAsync("git", options.Git, "Install Git.", cancellationToken),
            CheckContainerEngineAsync(cancellationToken),
            CheckAgentAsync(
                "claude",
                options.Claude,
                options.ResolveClaudeConfigDir(),
                "CLAUDE_CONFIG_DIR",
                "claude, then /login",
                cancellationToken),
            CheckAgentAsync(
                "codex",
                options.Codex,
                options.ResolveCodexHome(),
                "CODEX_HOME",
                "codex login",
                cancellationToken));

        return [CheckDataDirectory(), .. checks.SelectMany(c => c)];
    }

    private CheckResult CheckDataDirectory()
    {
        if (readOnly)
        {
            return new CheckResult(
                "data directory",
                CheckSeverity.Ok,
                Directory.Exists(options.DataDirectory) ? options.DataDirectory : $"{options.DataDirectory} (created on start)");
        }

        try
        {
            Directory.CreateDirectory(options.DataDirectory);

            // A unique name, created exclusively and deleted on close: never touches an existing file.
            var probeFile = Path.Combine(options.DataDirectory, $".write-check-{Guid.NewGuid():N}");
            using (new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return new CheckResult("data directory", CheckSeverity.Ok, options.DataDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CheckResult(
                "data directory",
                CheckSeverity.Error,
                $"Cannot write to {options.DataDirectory}: {e.Message} Set Factory:DataDirectory to a writable folder.");
        }
    }

    private async Task<List<CheckResult>> CheckContainerEngineAsync(CancellationToken cancellationToken)
    {
        var engine = options.ContainerEngine;
        var name = Path.GetFileNameWithoutExtension(engine.Command);
        var results = await CheckToolAsync(name, engine, "Install Podman (or set Factory:ContainerEngine:Command to docker).", cancellationToken);
        if (results[0].Severity == CheckSeverity.Error)
        {
            return results;
        }

        var info = await probe.RunAsync(engine.Command, ["info"], cancellationToken);
        results.Add(info is { ExitCode: 0 }
            ? new CheckResult($"{name} service", CheckSeverity.Ok, "running")
            : new CheckResult(
                $"{name} service",
                CheckSeverity.Error,
                $"'{engine.Command} info' failed, the engine is installed but not running. "
                + (name == "podman" ? "Start it: podman machine start." : "Start the Docker daemon.")));

        var compose = await probe.RunAsync(engine.Command, ["compose", "version"], cancellationToken);
        results.Add(compose is { ExitCode: 0 }
            ? new CheckResult($"{name} compose", CheckSeverity.Ok, VersionLine(compose.Output))
            : new CheckResult(
                $"{name} compose",
                CheckSeverity.Error,
                $"'{engine.Command} compose version' failed. "
                + (name == "podman" ? "Install podman-compose: pip install podman-compose." : "Install the Docker Compose plugin.")));

        return results;
    }

    private async Task<List<CheckResult>> CheckAgentAsync(
        string name,
        ToolOptions tool,
        string profileDir,
        string variable,
        string login,
        CancellationToken cancellationToken)
    {
        var results = await CheckToolAsync(name, tool, $"Install the {name} CLI.", cancellationToken);
        if (results[0].Severity == CheckSeverity.Error)
        {
            return results;
        }

        // Agents run from T-007 on; a missing profile must not block the rest of the factory until then.
        results.Add(Directory.Exists(profileDir)
            ? new CheckResult($"{name} profile", CheckSeverity.Ok, profileDir)
            : new CheckResult(
                $"{name} profile",
                CheckSeverity.Warning,
                $"The factory's own {name} profile {profileDir} does not exist, agent steps will fail. "
                + $"Sign in once with {variable} set to it: {variable}={profileDir} {login}."));

        return results;
    }

    private async Task<List<CheckResult>> CheckToolAsync(
        string name,
        ToolOptions tool,
        string installHint,
        CancellationToken cancellationToken)
    {
        var result = await probe.RunAsync(tool.Command, ["--version"], cancellationToken);
        if (result is null)
        {
            return [new CheckResult(name, CheckSeverity.Error, $"'{tool.Command}' is not on PATH. {installHint}")];
        }

        var version = result.ExitCode == 0 ? ToolVersion.Find(result.Output) : null;
        if (version is null)
        {
            return [new CheckResult(name, CheckSeverity.Error, $"'{tool.Command} --version' gave no version: {LastLine(result.Output)}")];
        }

        var min = ToolVersion.Parse(tool.MinVersion);
        var max = tool.MaxVersion is null ? null : ToolVersion.Parse(tool.MaxVersion);
        var range = max is null ? $"{min} or newer" : $"from {min} up to, not including, {max}";

        if (version < min || (max is not null && version >= max))
        {
            return [new CheckResult(name, CheckSeverity.Error, $"version {version} is outside the verified range: {range}.")];
        }

        return [new CheckResult(name, CheckSeverity.Ok, version.ToString())];
    }

    private static string LastLine(string output) => Lines(output).LastOrDefault() ?? "";

    /// <summary>"podman compose version" prints the podman banner first and the provider's version last.</summary>
    private static string VersionLine(string output) =>
        Lines(output).LastOrDefault(l => ToolVersion.Find(l) is not null) ?? LastLine(output);

    private static string[] Lines(string output) =>
        AnsiEscape().Replace(output, "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiEscape();
}
