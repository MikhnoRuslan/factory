using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Factory.Workspace;

/// <summary>
/// A CLI to run. <see cref="Environment"/> sets variables; a null value removes one inherited from the factory's own
/// environment (personal credentials must not reach the agent).
/// </summary>
public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StdinText,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string?>? Environment = null);

public sealed record ProcessOutcome(int? ExitCode, bool TimedOut, bool Cancelled, bool NotStarted, TimeSpan Duration, string Stderr);

/// <summary>
/// Runs a CLI in a worktree — an agent (PoC-1), a build, tests, the container engine: stdout line by line, the task through stdin which is always closed (Codex waits for it
/// otherwise), and the whole process tree killed on timeout or cancellation — the Codex <c>.cmd</c> shim starts node,
/// and the agent starts builds and tests.
/// </summary>
/// <remarks>
/// A grandchild can keep the output pipes open after the CLI exited (a build server). Reading the rest of the output
/// is therefore bounded: the runner never hangs on a pipe it does not own.
/// </remarks>
public static class ProcessRunner
{
    private const int MaxStderrChars = 64_000;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Characters cmd.exe interprets even inside the quoting .NET applies for executables.</summary>
    private static readonly System.Buffers.SearchValues<char> CmdMetacharacters = System.Buffers.SearchValues.Create("\"&|<>^%!\r\n");

    public static async Task<ProcessOutcome> RunAsync(ProcessSpec spec, Action<string> onStdoutLine, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSafeForBatch(spec);
        var startInfo = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var argument in spec.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in spec.Environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                startInfo.Environment.Remove(key);
            }
            else
            {
                startInfo.Environment[key] = value;
            }
        }

        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            return new ProcessOutcome(null, false, false, true, stopwatch.Elapsed, $"'{spec.FileName}' could not be started: {e.Message}");
        }

        using var timeout = new CancellationTokenSource(spec.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var stderr = new StringBuilder();
        var stderrTask = ReadLinesAsync(process.StandardError, line =>
        {
            lock (stderr)
            {
                if (stderr.Length < MaxStderrChars)
                {
                    stderr.AppendLine(line);
                }
            }
        });
        var stdoutTask = ReadLinesAsync(process.StandardOutput, line =>
        {
            if (line.Length > 0)
            {
                onStdoutLine(line);
            }
        });

        await WriteStdinAsync(process, spec.StdinText, linked.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
            await DrainAsync(stdoutTask, stderrTask);
            return new ProcessOutcome(process.ExitCode, false, false, false, stopwatch.Elapsed, Text(stderr));
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await DrainAsync(stdoutTask, stderrTask);
            var timedOut = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            return new ProcessOutcome(null, timedOut, !timedOut, false, stopwatch.Elapsed, Text(stderr));
        }
    }

    /// <summary>
    /// Writes the task and closes stdin. A CLI that exits before reading it (bad arguments, missing login) breaks the
    /// pipe; that is not a reason to kill it — its exit code and stderr tell what happened.
    /// </summary>
    private static async Task WriteStdinAsync(Process process, string? text, CancellationToken cancellationToken)
    {
        try
        {
            if (text is not null)
            {
                await process.StandardInput.WriteAsync(text.AsMemory(), cancellationToken);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // Broken pipe, or the run is being cancelled: the wait below handles both.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
            }
        }
    }

    private static Task ReadLinesAsync(StreamReader reader, Action<string> onLine) => Task.Run(async () =>
    {
        try
        {
            while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
            {
                onLine(line);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The pipe went away with the process.
        }
    });

    /// <summary>Waits for the rest of the output, but not forever: a lingering grandchild may hold the pipes.</summary>
    private static async Task DrainAsync(Task stdout, Task stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(DrainTimeout);
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>
    /// A <c>.cmd</c> shim (the Codex CLI on Windows) runs through cmd.exe, which reparses arguments; values that cmd
    /// would interpret are refused rather than risk running something else. The task itself goes through stdin.
    /// </summary>
    private static void RequireSafeForBatch(ProcessSpec spec)
    {
        var extension = Path.GetExtension(spec.FileName);
        if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var unsafeArgument = spec.Arguments.FirstOrDefault(a => a.AsSpan().IndexOfAny(CmdMetacharacters) >= 0);
        if (unsafeArgument is not null)
        {
            throw new ArgumentException($"'{unsafeArgument}' cannot be passed through the batch file {spec.FileName}.", nameof(spec));
        }
    }

    private static string Text(StringBuilder stderr)
    {
        lock (stderr)
        {
            return stderr.ToString();
        }
    }
}
