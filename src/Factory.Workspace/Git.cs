using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Factory.Workspace;

public sealed record GitResult(int ExitCode, string Output, string Error);

/// <summary>A git command that failed; the message carries the command and git's own error text.</summary>
public sealed class GitException(string command, int exitCode, string error)
    : Exception($"git {command} failed with exit code {exitCode}: {error.Trim()}")
{
    public int ExitCode { get; } = exitCode;
    public string Error { get; } = error;
}

/// <summary>
/// The remote refused the push of a task branch: someone else created or moved a branch of that name since the factory
/// chose it or last pushed it (T-047). Retrying does not help; the task stops for a human.
/// </summary>
public sealed class BranchConflictException(string branch, string? expected, string? found)
    : Exception($"The branch '{branch}' on the remote is at {found ?? "nothing"}, the factory expected {expected ?? "no branch"}: someone else pushed to it.")
{
    public string Branch { get; } = branch;
}

/// <summary>
/// Runs the git CLI: arguments as a list (no shell quoting), no prompts, both streams read while waiting, and the
/// process killed on timeout or cancellation.
/// </summary>
public sealed class GitRunner(string executable = "git", TimeSpan? timeout = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(10);

    /// <summary>Runs git and throws <see cref="GitException"/> on a non-zero exit; returns trimmed standard output.</summary>
    public Task<string> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunAsync(workingDirectory, arguments, null, cancellationToken);

    /// <summary>
    /// Same, with extra git configuration for this git process only (credentials of a remote). It is passed in
    /// <c>GIT_CONFIG_*</c> variables after the ones the factory process already has, so those still apply, and never
    /// appears on the command line.
    /// </summary>
    public async Task<string> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? config, CancellationToken cancellationToken)
    {
        var result = await TryRunAsync(workingDirectory, arguments, config, cancellationToken);
        return result.ExitCode == 0
            ? result.Output.Trim()
            : throw new GitException(string.Join(' ', arguments), result.ExitCode, result.Error);
    }

    public Task<GitResult> TryRunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        TryRunAsync(workingDirectory, arguments, null, cancellationToken);

    public async Task<GitResult> TryRunAsync(string workingDirectory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // Never wait for a password: a missing credential must fail, not hang the worker.
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        if (config is { Count: > 0 })
        {
            var count = startInfo.Environment.TryGetValue("GIT_CONFIG_COUNT", out var existing)
                && int.TryParse(existing, NumberStyles.None, CultureInfo.InvariantCulture, out var inherited)
                    ? inherited
                    : 0;
            foreach (var (key, value) in config)
            {
                startInfo.Environment[$"GIT_CONFIG_KEY_{count}"] = key;
                startInfo.Environment[$"GIT_CONFIG_VALUE_{count}"] = value;
                count++;
            }

            startInfo.Environment["GIT_CONFIG_COUNT"] = count.ToString(CultureInfo.InvariantCulture);
        }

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
            throw new GitException(string.Join(' ', arguments), -1, $"'{executable}' could not be started: {e.Message}");
        }

        using var started = process;
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);

        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var error = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            return new GitResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);

                // Kill only signals: wait until git is gone, so a lock held by the caller is not released while git
                // still has files open.
                using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(exit.Token);
            }
            catch (Exception e) when (e is InvalidOperationException or OperationCanceledException)
            {
                // Already exited, or did not stop in time: nothing more to do here.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new GitException(string.Join(' ', arguments), -1, $"did not finish in {_timeout.TotalMinutes:0.#} min");
        }
    }
}

/// <summary>
/// Credentials for git talking to a remote (fetch, push), given to each such git process as runtime configuration in
/// its environment: never in the remote URL, the repository config or the worktree, so agents working in a worktree do
/// not see them. The SCM gateway provides them from the factory's own secrets (ADR-0013); without them git uses
/// whatever credentials the machine has.
/// </summary>
public interface IGitCredentials
{
    /// <summary>Git configuration (key → value) for working with <paramref name="remoteUrl"/>; empty when the factory has none for it.</summary>
    IReadOnlyDictionary<string, string> ConfigFor(string remoteUrl);
}

/// <summary>
/// An exclusive lock on a project's repository across processes: operations that change shared refs or the worktree
/// list (fetch, worktree add and remove) take it. Commits inside one worktree do not need it (PoC-2).
/// </summary>
internal sealed class RepositoryLock : IAsyncDisposable
{
    private readonly FileStream _file;

    private RepositoryLock(FileStream file) => _file = file;

    public static async Task<RepositoryLock> AcquireAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new RepositoryLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1));
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new TimeoutException($"The repository lock {path} was not free within {timeout.TotalSeconds:0} s.", e);
            }
        }
    }

    /// <summary>Takes the lock if it is free right now; null when someone holds it.</summary>
    public static Task<RepositoryLock?> TryAcquireAsync(string path)
    {
        try
        {
            return Task.FromResult<RepositoryLock?>(new RepositoryLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult<RepositoryLock?>(null);
        }
    }

    public ValueTask DisposeAsync() => _file.DisposeAsync();
}
