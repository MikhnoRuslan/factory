using System.Diagnostics;
using System.Text;

namespace Isolation.Poc;

public sealed record CliResult(int ExitCode, string Stdout, string Stderr, TimeSpan Duration)
{
    public bool Ok => ExitCode == 0;
    public string Output => (Stdout + Stderr).Trim();
}

public static class Cli
{
    public static async Task<CliResult> RunAsync(
        string file,
        IEnumerable<string> args,
        string workDir,
        IReadOnlyDictionary<string, string>? env = null,
        TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in env ?? new Dictionary<string, string>())
        {
            psi.Environment[key] = value;
        }

        var stopwatch = Stopwatch.StartNew();
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return new CliResult(-1, await stdout, await stderr + "\nTIMEOUT", stopwatch.Elapsed);
        }

        return new CliResult(process.ExitCode, await stdout, await stderr, stopwatch.Elapsed);
    }

    public static Task<CliResult> Git(string workDir, params string[] args) => RunAsync("git", args, workDir);

    public static Task<CliResult> Podman(string workDir, params string[] args) => RunAsync("podman", args, workDir);
}
