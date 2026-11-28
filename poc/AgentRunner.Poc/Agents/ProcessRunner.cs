using System.Diagnostics;
using System.Text;

namespace AgentRunner.Poc.Agents;

public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StdinText,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string>? Environment = null);

public sealed record ProcessOutcome(int? ExitCode, bool TimedOut, bool Cancelled, TimeSpan Duration, string Stderr);

/// <summary>
/// Runs a CLI process, streams stdout line by line, always closes stdin (Codex waits for stdin otherwise)
/// and kills the whole process tree on timeout or cancellation (the Codex .cmd shim spawns node).
/// </summary>
public static class ProcessRunner
{
    private const int MaxStderrChars = 64_000;

    public static async Task<ProcessOutcome> RunAsync(
        ProcessSpec spec,
        Action<string> onStdoutLine,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(spec.FileName)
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
            psi.ArgumentList.Add(argument);
        }

        if (spec.Environment is not null)
        {
            foreach (var (key, value) in spec.Environment)
            {
                psi.Environment[key] = value;
            }
        }

        using var timeoutCts = new CancellationTokenSource(spec.Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        process.Start();

        if (spec.StdinText is not null)
        {
            await process.StandardInput.WriteAsync(spec.StdinText);
        }

        process.StandardInput.Close();

        var stderr = new StringBuilder();
        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                if (stderr.Length < MaxStderrChars)
                {
                    stderr.AppendLine(line);
                }
            }
        });

        var stdoutTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length > 0)
                {
                    onStdoutLine(line);
                }
            }
        });

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            return new ProcessOutcome(process.ExitCode, false, false, stopwatch.Elapsed, stderr.ToString());
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            var timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            return new ProcessOutcome(null, timedOut, !timedOut, stopwatch.Elapsed, stderr.ToString());
        }
    }
}
