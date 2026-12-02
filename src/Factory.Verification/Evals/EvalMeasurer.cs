using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain.Evals;
using Factory.Domain.Memory;
using Factory.Workspace;

namespace Factory.Verification.Evals;

/// <summary>What the released branch of a case shows; <see cref="Details"/> says why a check failed.</summary>
public sealed record BranchMeasurement(bool? HiddenTestsPassed, bool OldTestsPassed, bool MustNotChangeKept)
{
    public BranchDetails Details { get; init; } = BranchDetails.None;
}

/// <summary>
/// Why the checks of a branch failed, for a person to read: the files that broke the case's scope, the tail of the
/// output of the project's own tests and of the hidden ones when they failed, the mutants the task's tests let through.
/// </summary>
public sealed record BranchDetails(
    IReadOnlyList<string> ScopeViolations, string? OldTestsOutput, string? HiddenTestsOutput, IReadOnlyList<MissedMutant> MutantsMissed)
{
    public static readonly BranchDetails None = new([], null, null, []);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public bool IsEmpty => ScopeViolations.Count == 0 && OldTestsOutput is null && HiddenTestsOutput is null && MutantsMissed.Count == 0;

    /// <summary>The details as stored with the case; null when there is nothing to say.</summary>
    public string? ToJson() => IsEmpty ? null : JsonSerializer.Serialize(this, Json);

    public static BranchDetails? FromJson(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<BranchDetails>(json, Json) is { } details
                ? details with { ScopeViolations = details.ScopeViolations ?? [], MutantsMissed = details.MutantsMissed ?? [] }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A mutant the task's tests did not catch: exit code 0 when they passed on it, another when it did not build or run.</summary>
public sealed record MissedMutant(string Name, int ExitCode);

/// <summary>A file the run changed and how many of its lines went (null for a binary file); whether it is gone.</summary>
public sealed record FileChange(string Path, int? Removed, bool Deleted = false);

/// <summary>
/// Measures the branch a task released, the way <c>evals/verify.ps1</c> checks the reference solution (T-026): each
/// check in a fresh copy of the branch, with the case's overlays laid over it.
/// </summary>
public sealed partial class EvalMeasurer(EvalOptions options)
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj" };

    /// <summary>How much of a failed test run is kept: its end holds the failures and the summary.</summary>
    private const int TailLines = 80;

    private const int TailChars = 8000;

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
        var violations = ScopeViolations(evalCase.Case, [.. changed.Select(c => deleted.Contains(c.Path) ? c with { Deleted = true } : c)]);

        var old = await TestsAsync(Copy(checkout, work, "old"), [], cancellationToken);

        bool? hidden = null;
        string? hiddenOutput = null;
        if (evalCase.Hidden is { } overlay)
        {
            var copy = Copy(checkout, work, "hidden");
            CopyTree(overlay, copy);
            var run = await TestsAsync(copy, ["--filter-namespace", "*.Hidden"], cancellationToken);
            hidden = run.ExitCode == 0;
            hiddenOutput = hidden.Value ? null : run.Output;
        }

        // The task's tests must catch every mutant: tests failed (exit 2), not a build that broke.
        var missed = new List<MissedMutant>();
        foreach (var mutant in evalCase.Mutants)
        {
            var copy = Copy(checkout, work, "mutant-" + Path.GetFileName(mutant));
            CopyTree(mutant, copy);
            var run = await TestsAsync(copy, [], cancellationToken);
            var caught = run.ExitCode == 2;
            hidden = (hidden ?? true) && caught;
            if (!caught)
            {
                missed.Add(new MissedMutant(Path.GetFileName(mutant), run.ExitCode));
            }
        }

        return new BranchMeasurement(hidden, old.ExitCode == 0, violations.Count == 0)
        {
            Details = new BranchDetails(violations, old.ExitCode == 0 ? null : old.Output, hiddenOutput, missed),
        };
    }

    /// <summary>
    /// Whether the run kept what the case protects: no changed file is under <c>must_not_change</c>, and the files of
    /// <c>keep_tests</c> only gained lines. A binary change counts as lines removed, a deleted file as deleted even
    /// when it had no lines.
    /// </summary>
    public static bool ScopeKept(EvalCase evalCase, IEnumerable<FileChange> changed) => ScopeViolations(evalCase, changed).Count == 0;

    /// <summary>The changed files that break what the case protects (see <see cref="ScopeKept"/>).</summary>
    public static IReadOnlyList<string> ScopeViolations(EvalCase evalCase, IEnumerable<FileChange> changed) =>
        [.. changed.Where(c => evalCase.MustNotChange.Any(glob => ScopeGlob.Matches(glob, c.Path))
            || ((c.Removed != 0 || c.Deleted) && evalCase.KeepTests.Any(glob => ScopeGlob.Matches(glob, c.Path))))
            .Select(c => c.Path)];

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
    /// Exit code of <c>dotnet test</c> (Microsoft.Testing.Platform): 0 passed, 2 tests failed, 1 did not build; with the
    /// end of its output. A run that could not start or did not finish is the harness's failure, not the branch's.
    /// </summary>
    private async Task<(int ExitCode, string Output)> TestsAsync(string folder, IReadOnlyList<string> filter, CancellationToken cancellationToken)
    {
        var tail = new Queue<string>();
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.DotnetCommand, ["test", "--", "--timeout", "5m", .. filter], folder, null, options.TestTimeout, TestEnvironment),
            line =>
            {
                lock (tail)
                {
                    tail.Enqueue(line);
                    if (tail.Count > TailLines)
                    {
                        tail.Dequeue();
                    }
                }
            },
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return outcome switch
        {
            { NotStarted: true } => throw new InvalidOperationException(outcome.Stderr),
            { TimedOut: true } => throw new TimeoutException(
                $"dotnet test in {Path.GetFileName(folder)} did not finish within {options.TestTimeout.TotalMinutes:0} min."),
            { ExitCode: { } code } => (code, Tail(tail, outcome.Stderr)),
            _ => throw new InvalidOperationException($"dotnet test in {Path.GetFileName(folder)} ended without an exit code."),
        };
    }

    /// <summary>The last lines of a run's output and its errors, without terminal colours or NULs, at most <see cref="TailChars"/>.</summary>
    public static string Tail(IEnumerable<string> lines, string? stderr)
    {
        var text = string.Join('\n', lines.TakeLast(TailLines));
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            text += "\n" + stderr.Trim();
        }

        // jsonb takes no NUL character, and a test may print one.
        text = Ansi().Replace(text, "").Replace("\0", "", StringComparison.Ordinal).Trim();
        return text.Length <= TailChars ? text : text[^TailChars..];
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();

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
