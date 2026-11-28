using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Factory.Api.Startup;

public sealed record ProbeResult(int ExitCode, string Output);

/// <summary>Runs a CLI briefly to see whether it is there and what it reports.</summary>
public interface IToolProbe
{
    /// <summary>Returns null when the command is not found.</summary>
    Task<ProbeResult?> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

public sealed class ProcessToolProbe : IToolProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<ProbeResult?> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var executable = ExecutableResolver.Resolve(command);
        if (executable is null)
        {
            return null;
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Win32Exception e)
        {
            // Reported against this tool only; the other checks still run.
            return new ProbeResult(-1, $"'{executable}' could not be started: {e.Message}");
        }

        using var started = process;
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        // Both streams are read while waiting, so a chatty tool cannot block on a full pipe.
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return new ProbeResult(process.ExitCode, (await stdout + "\n" + await stderr).Trim());
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancellation: never leave the tool (or a .cmd shim's node child) running.
            KillTree(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return new ProbeResult(-1, $"'{command} {string.Join(' ', arguments)}' did not finish in {Timeout.TotalSeconds:0} s.");
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }
}

/// <summary>
/// Finds an executable the way a shell would. On Windows <see cref="Process.Start(ProcessStartInfo)"/> without the
/// shell only tries <c>.exe</c>, while npm installs CLIs such as codex as <c>.cmd</c> shims, so PATHEXT is applied here.
/// </summary>
public static class ExecutableResolver
{
    private const UnixFileMode ExecuteBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static string? Resolve(string command)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];

        if (command.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || command.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return FirstExisting(Path.GetFullPath(command), extensions);
        }

        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        return directories.Select(d => FirstExisting(Path.Combine(d.Trim('"'), command), extensions)).FirstOrDefault(p => p is not null);
    }

    private static string? FirstExisting(string path, string[] extensions)
    {
        if (OperatingSystem.IsWindows())
        {
            // A bare "claude" next to "claude.exe" is often a POSIX script for Git Bash; Windows cannot start it.
            return extensions.Select(e => path + e).Concat(Path.HasExtension(path) ? [path] : []).FirstOrDefault(File.Exists);
        }

        // A non-executable file earlier on PATH must not shadow a working one.
        return File.Exists(path) && (File.GetUnixFileMode(path) & ExecuteBits) != 0 ? path : null;
    }
}
