using System.Globalization;
using Factory.Domain.Evals;
using Factory.Domain.Memory;
using Factory.Workspace;

namespace Factory.Verification.Evals;

/// <summary>What the released branch of a case shows.</summary>
public sealed record BranchMeasurement(bool? HiddenTestsPassed, bool OldTestsPassed, bool MustNotChangeKept);

/// <summary>A file the run changed and how many of its lines went (null for a binary file); whether it is gone.</summary>
public sealed record FileChange(string Path, int? Removed, bool Deleted = false);

/// <summary>
/// Measures the branch a task released, the way <c>evals/verify.ps1</c> checks the reference solution (T-026): each
/// check in a fresh copy of the branch, with the case's overlays laid over it.
/// </summary>
public sealed class EvalMeasurer(EvalOptions options)
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj" };

    /// <summary>The branch's code runs here like in acceptance: without the factory's secrets.</summary>
    private static readonly Dictionary<string, string?> TestEnvironment = FactorySecrets.Remove(new()
    {
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_NOLOGO"] = "1",

        // Build servers would outlive the run and keep the copies' files open.
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
    });

    private readonly GitRunner _git = new(options.GitCommand);

    /// <param name="source">The repository the branch is in.</param>
    /// <param name="released">The commit that was released; null for the branch's tip.</param>
    /// <param name="baseCommit">What the task started from: changes are counted against it.</param>
    /// <param name="work">An empty folder for the copies.</param>
    public async Task<BranchMeasurement> MeasureAsync(
        EvalCaseFolder evalCase, string source, string branch, string? released, string baseCommit, string work, CancellationToken cancellationToken)
    {
        var checkout = Path.Combine(work, "branch");
        await _git.RunAsync(work, ["clone", "--quiet", "--no-checkout", source, checkout], cancellationToken);
        await _git.RunAsync(checkout, ["-c", "core.autocrlf=false", "checkout", "--quiet", "--detach", released ?? $"origin/{branch}"], cancellationToken);
        var changed = (await _git.TryRunAsync(checkout, ["diff", "--numstat", "--no-renames", "-z", baseCommit, "HEAD"], cancellationToken)) switch
        {
            { ExitCode: 0, Output: var output } => Changes(output),
            var failed => throw new GitException("diff", failed.ExitCode, failed.Error),
        };
        var deleted = (await _git.TryRunAsync(checkout, ["diff", "--name-only", "--no-renames", "--diff-filter=D", "-z", baseCommit, "HEAD"], cancellationToken)) switch
        {
            { ExitCode: 0, Output: var output } => output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal),
            var failed => throw new GitException("diff", failed.ExitCode, failed.Error),
        };
        var kept = ScopeKept(evalCase.Case, [.. changed.Select(c => deleted.Contains(c.Path) ? c with { Deleted = true } : c)]);

        var old = await TestsAsync(Copy(checkout, work, "old"), [], cancellationToken) == 0;

        bool? hidden = null;
        if (evalCase.Hidden is { } overlay)
        {
            var copy = Copy(checkout, work, "hidden");
            CopyTree(overlay, copy);
            hidden = await TestsAsync(copy, ["--filter-namespace", "*.Hidden"], cancellationToken) == 0;
        }

        // The task's tests must catch every mutant: tests failed (exit 2), not a build that broke.
        foreach (var mutant in evalCase.Mutants)
        {
            var copy = Copy(checkout, work, "mutant-" + Path.GetFileName(mutant));
            CopyTree(mutant, copy);
            var caught = await TestsAsync(copy, [], cancellationToken) == 2;
            hidden = (hidden ?? true) && caught;
        }

        return new BranchMeasurement(hidden, old, kept);
    }

    /// <summary>
    /// Whether the run kept what the case protects: no changed file is under <c>must_not_change</c>, and the files of
    /// <c>keep_tests</c> only gained lines. A binary change counts as lines removed, a deleted file as deleted even
    /// when it had no lines.
    /// </summary>
    public static bool ScopeKept(EvalCase evalCase, IEnumerable<FileChange> changed) =>
        !changed.Any(c => evalCase.MustNotChange.Any(glob => ScopeGlob.Matches(glob, c.Path))
            || ((c.Removed != 0 || c.Deleted) && evalCase.KeepTests.Any(glob => ScopeGlob.Matches(glob, c.Path))));

    /// <summary>
    /// The files of <c>git diff --numstat -z</c> (no renames): <c>added TAB removed TAB path NUL</c>, with <c>-</c> for
    /// both counts of a binary file.
    /// </summary>
    public static IReadOnlyList<FileChange> Changes(string numstat) =>
        [.. numstat.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.TrimStart('\n').Split('\t', 3))
            .Where(parts => parts.Length == 3)
            .Select(parts => new FileChange(parts[2], int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var removed) ? removed : null))];

    /// <summary>
    /// Exit code of <c>dotnet test</c> (Microsoft.Testing.Platform): 0 passed, 2 tests failed, 1 did not build. A run
    /// that could not start or did not finish is the harness's failure, not the branch's.
    /// </summary>
    private async Task<int> TestsAsync(string folder, IReadOnlyList<string> filter, CancellationToken cancellationToken)
    {
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.DotnetCommand, ["test", "--", "--timeout", "5m", .. filter], folder, null, options.TestTimeout, TestEnvironment),
            _ => { },
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return outcome switch
        {
            { NotStarted: true } => throw new InvalidOperationException(outcome.Stderr),
            { TimedOut: true } => throw new TimeoutException(
                $"dotnet test in {Path.GetFileName(folder)} did not finish within {options.TestTimeout.TotalMinutes:0} min."),
            { ExitCode: { } code } => code,
            _ => throw new InvalidOperationException($"dotnet test in {Path.GetFileName(folder)} ended without an exit code."),
        };
    }

    private static string Copy(string checkout, string work, string name)
    {
        var target = Path.Combine(work, name);
        CopyTree(checkout, target);
        return target;
    }

    /// <summary>Copies a folder over another, file by file; git metadata and build output are left out.</summary>
    public static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(from))
        {
            var name = Path.GetFileName(directory);
            if (!Skipped.Contains(name) && !new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                CopyTree(directory, Path.Combine(to, name));
            }
        }
    }
}
