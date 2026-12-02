using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Factory.Domain.Profiles;
using Factory.Workspace;

namespace Factory.Verification.Gates;

/// <summary>The gates of acceptance (ADR-0011): tests here, <c>build</c> is the environment's (T-015), security ones are <see cref="SecurityScanners"/>'s (T-017).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GateKind>))]
public enum GateKind
{
    Unit,
    Integration,
    Property,
    Lint,
    Coverage,
    Mutation,
    Sast,
    Sca,
    Secrets,
    Policies,
}

[JsonConverter(typeof(JsonStringEnumConverter<GateStatus>))]
public enum GateStatus
{
    Passed,
    Failed,

    /// <summary>Turned off in the profile, or nothing to run on this iteration (a fix with no failed integration tests).</summary>
    Skipped,

    /// <summary>On, but neither the profile nor the repository's stack names a command.</summary>
    NotConfigured,
}

/// <summary>Why the gates run: the first acceptance, a fix iteration, the last run before release, or the baseline on the base commit.</summary>
public enum GatePurpose
{
    Acceptance,
    Fix,
    Release,
    Baseline,
}

/// <summary>What the gates need besides the worktree and its environment.</summary>
/// <param name="FailedIntegration">Integration tests that failed on the previous run; a fix iteration runs only them (and the profile's fix_filter).</param>
/// <param name="Only">Run only these gates (the full integration run before release); null runs all.</param>
public sealed record GateRun(
    GatePurpose Purpose,
    string BaseCommit,
    Baseline? Baseline = null,
    IReadOnlyCollection<string>? FailedIntegration = null,
    IReadOnlyCollection<GateKind>? Only = null);

/// <param name="Failed">Every failing test (or <see cref="AcceptanceGates.ExitCodeFailure"/> when the command left no results).</param>
/// <param name="NewFailures">Failures the baseline does not have: these block.</param>
/// <param name="KnownFailures">Failures that were on the base commit already: reported, not blocking.</param>
/// <param name="Flaky">Failed on the first run, passed on the retry.</param>
/// <param name="Findings">What a security gate found; <paramref name="NewFailures"/> are the blocking ones.</param>
/// <param name="Score">New-line coverage or diff mutation score, percent; null when nothing changed is measurable.</param>
public sealed record GateResult(
    GateKind Kind,
    GateStatus Status,
    string? Command,
    TimeSpan Duration,
    string Summary,
    IReadOnlyList<string> Failed,
    IReadOnlyList<string> NewFailures,
    IReadOnlyList<string> KnownFailures,
    IReadOnlyList<string> Flaky,
    double? Score = null,
    int? Threshold = null,
    IReadOnlyList<SurvivedMutant>? Escaped = null,
    string Output = "",
    IReadOnlyList<SecurityFinding>? Findings = null);

/// <summary>Failures on a base commit per gate: what a task is not blamed for.</summary>
public sealed record Baseline(string Commit, IReadOnlyDictionary<GateKind, IReadOnlyList<string>> Failures, string? Error = null)
{
    public IReadOnlyList<string> For(GateKind kind) => Failures.TryGetValue(kind, out var failures) ? failures : [];
}

/// <summary>
/// Runs the test gates on a prepared worktree (ADR-0011): unit, integration, property and lint by their commands,
/// then new-line coverage and the mutation score on changed lines. Every gate runs to the end, its failures are
/// compared with the baseline (only new ones block), and a failed test gets one retry against flakiness.
/// </summary>
/// <remarks>
/// Commands come from the profile or from the repository's stack. In a command, <c>{results}</c> is the folder for
/// its result files (TRX, JUnit XML, cobertura, Stryker's JSON), <c>{base}</c> the task's base commit and
/// <c>{filter}</c> a <c>dotnet test --filter</c> option for the tests to run (empty when all run). They are also in
/// <c>FACTORY_RESULTS_DIR</c>, <c>FACTORY_BASE_COMMIT</c> and <c>FACTORY_TEST_FILTER</c>.
/// </remarks>
public sealed class AcceptanceGates(VerificationOptions options, AcceptanceEnvironment environment, WorkspaceManager workspaces)
{
    /// <summary>Stands for "the command failed and left no test results" in failure lists.</summary>
    public const string ExitCodeFailure = "(command failed)";

    /// <summary>The command ran out of time or could not start: never a failure the base commit is known for.</summary>
    public const string TimedOut = "(timed out)";

    public const string NotStarted = "(did not start)";

    private static readonly string[] Markers = [ExitCodeFailure, TimedOut, NotStarted];

    private static readonly GateKind[] TestGates = [GateKind.Unit, GateKind.Integration, GateKind.Property, GateKind.Lint];

    public async Task<IReadOnlyList<GateResult>> RunAsync(TaskWorkspace workspace, PreparedEnvironment prepared, TestGates settings, GateRun run, CancellationToken cancellationToken = default)
    {
        var defaults = Defaults(workspace.Path);
        var results = new List<GateResult>();
        foreach (var kind in TestGates.Where(k => run.Only is null || run.Only.Contains(k)))
        {
            results.Add(await RunTestGateAsync(workspace, prepared, kind, Settings(settings, kind), defaults.GetValueOrDefault(kind), run, cancellationToken));
        }

        if (run.Purpose == GatePurpose.Baseline)
        {
            return results;
        }

        if (run.Only is null || run.Only.Contains(GateKind.Coverage))
        {
            results.Add(await CoverageAsync(workspace, prepared, settings.Coverage, run, cancellationToken));
        }

        if (run.Only is null || run.Only.Contains(GateKind.Mutation))
        {
            results.Add(await MutationAsync(workspace, prepared, settings.Mutation, defaults.GetValueOrDefault(GateKind.Mutation), run, cancellationToken));
        }

        return results;
    }

    /// <summary>The failures of a baseline run, for <see cref="Baseline"/>.</summary>
    public static IReadOnlyDictionary<GateKind, IReadOnlyList<string>> Failures(IEnumerable<GateResult> baselineRun) =>
        baselineRun.Where(r => r.Status == GateStatus.Failed).ToDictionary(r => r.Kind, r => r.Failed);

    /// <summary>
    /// Commands the repository's stack implies. .NET: <c>dotnet test</c> with TRX and cobertura (VSTest; a repository
    /// on Microsoft.Testing.Platform sets its own), <c>dotnet format --verify-no-changes</c>, Stryker on the solution
    /// (with its Microsoft.Testing.Platform runner when the repository's tests run there: VSTest finds no test host).
    /// Node: the package's <c>test</c> and <c>lint</c> scripts. Integration and property tests have no default.
    /// </summary>
    public static IReadOnlyDictionary<GateKind, string> Defaults(string repository)
    {
        var commands = new Dictionary<GateKind, string>();
        var testingPlatform = BuildCommands.UsesTestingPlatform(repository);
        string? target;
        try
        {
            target = BuildCommands.DotnetTarget(repository);
        }
        catch (EnvironmentException)
        {
            target = null;
        }

        if (target is not null)
        {
            if (!testingPlatform)
            {
                commands[GateKind.Unit] = $"dotnet test {target} --no-build {{filter}} --logger trx --results-directory {{results}} --collect \"Code Coverage;Format=cobertura\"";
            }

            commands[GateKind.Lint] = $"dotnet format {target} --verify-no-changes --no-restore";
            if (target.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                var runner = testingPlatform ? " --test-runner mtp" : "";
                commands[GateKind.Mutation] = $"dotnet stryker --solution {target}{runner} --since:{{base}} --reporter json --output {{results}}";
            }
        }

        if (BuildCommands.NodeManager(repository) is { } manager)
        {
            if (BuildCommands.HasScript(repository, "test"))
            {
                commands.TryAdd(GateKind.Unit, $"{manager} test");
            }

            if (BuildCommands.HasScript(repository, "lint"))
            {
                commands.TryAdd(GateKind.Lint, $"{manager} run lint");
            }
        }

        return commands;
    }

    /// <summary>A <c>dotnet test --filter</c> expression for these tests, plus an extra expression (the profile's fix_filter).</summary>
    public static string? FilterExpression(IEnumerable<string> tests, string? extra = null)
    {
        var parts = tests
            .Where(t => !Markers.Contains(t))
            .Select(t => t.Split('(')[0].Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(t => $"FullyQualifiedName={EscapeFilter(t)}")
            .ToList();
        if (!string.IsNullOrWhiteSpace(extra))
        {
            parts.Add($"({extra.Trim()})");
        }

        return parts.Count == 0 ? null : string.Join('|', parts);
    }

    private async Task<GateResult> RunTestGateAsync(
        TaskWorkspace workspace, PreparedEnvironment prepared, GateKind kind, GateSettings settings, string? defaultCommand, GateRun run, CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            return Result(kind, GateStatus.Skipped, null, TimeSpan.Zero, "Turned off in the profile.");
        }

        var command = string.IsNullOrWhiteSpace(settings.Command) ? defaultCommand : settings.Command;
        if (command is null)
        {
            return Result(kind, GateStatus.NotConfigured, null, TimeSpan.Zero, $"No command: set acceptance.tests.{Name(kind)}.command in the profile.");
        }

        // A fix iteration runs only the integration tests that failed last time, plus the profile's filter (PoC-4).
        string? filter = null;
        if (kind == GateKind.Integration && run.Purpose == GatePurpose.Fix)
        {
            // A run that never got to report tests (did not start, timed out, crashed) is repeated in full.
            var failed = run.FailedIntegration ?? [];
            if (!failed.Any(Markers.Contains))
            {
                filter = FilterExpression(failed, (settings as IntegrationGateSettings)?.FixFilter);
                if (filter is null)
                {
                    return Result(kind, GateStatus.Skipped, command, TimeSpan.Zero, "No integration test failed last time.");
                }
            }
        }

        var first = await RunCommandAsync(workspace, prepared, kind, command, run, filter, "", cancellationToken);
        // A command that timed out or did not start is the task's problem whatever the base commit did.
        var known = (run.Baseline?.For(kind) ?? []).Except([TimedOut, NotStarted], StringComparer.Ordinal).ToList();
        var newFailures = first.Failed.Except(known, StringComparer.Ordinal).ToList();
        var flaky = new List<string>();

        // One retry of what failed (ADR-0011). Without result files there is nothing to filter on: the whole command again.
        if (newFailures.Count > 0 && run.Purpose != GatePurpose.Baseline)
        {
            var retryFilter = first.HasResults && kind != GateKind.Lint ? FilterExpression(newFailures) : filter;
            var retry = await RunCommandAsync(workspace, prepared, kind, command, run, retryFilter, "-retry", cancellationToken);
            // Flaky means the test ran again and passed: one missing from the retry (the filter did not match it,
            // it was skipped) still fails.
            var stillFailing = retry.HasResults && first.HasResults
                ? newFailures.Where(f => !retry.Passed.Contains(f) || retry.Failed.Any(Markers.Contains)).ToList()
                : retry.Failed.Count > 0 ? newFailures : [];
            flaky = [.. newFailures.Except(stillFailing, StringComparer.Ordinal)];
            newFailures = stillFailing;
        }

        var knownHere = first.Failed.Intersect(known, StringComparer.Ordinal).ToList();
        var status = newFailures.Count == 0 ? GateStatus.Passed : GateStatus.Failed;
        var summary = status == GateStatus.Passed
            ? $"{first.Total} tests" + (knownHere.Count > 0 ? $", {knownHere.Count} failing on the base commit too" : "") + (flaky.Count > 0 ? $", {flaky.Count} flaky" : "")
            : $"{newFailures.Count} new failures of {first.Total} tests";
        if (!first.HasResults)
        {
            summary = status == GateStatus.Passed ? (first.Failed.Count > 0 ? "Failed on the base commit too" : "Passed") : $"Exit code {first.ExitCode}";
        }

        return new GateResult(kind, status, command, first.Duration, summary, first.Failed, newFailures, knownHere, flaky, Output: first.Output);
    }

    private async Task<GateResult> CoverageAsync(TaskWorkspace workspace, PreparedEnvironment prepared, CoverageGateSettings settings, GateRun run, CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            return Result(GateKind.Coverage, GateStatus.Skipped, null, TimeSpan.Zero, "Turned off in the profile.");
        }

        // Its own command if the profile has one; otherwise the cobertura reports the unit tests left.
        var started = DateTime.UtcNow;
        var output = "";
        string directory;
        if (!string.IsNullOrWhiteSpace(settings.Command))
        {
            var ran = await RunCommandAsync(workspace, prepared, GateKind.Coverage, settings.Command, run, null, "", cancellationToken);
            output = ran.Output;
            directory = ResultsDirectory(workspace, GateKind.Coverage, "");
            if (ran.Failed.Contains(TimedOut) || ran.Failed.Contains(NotStarted))
            {
                return new GateResult(GateKind.Coverage, GateStatus.Failed, settings.Command, ran.Duration, $"The coverage command {ran.Failed[0]}.",
                    ran.Failed, ran.Failed, [], [], Output: output);
            }
        }
        else
        {
            directory = ResultsDirectory(workspace, GateKind.Unit, "");
        }

        var reports = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.cobertura.xml", SearchOption.AllDirectories).ToList()
            : [];
        if (reports.Count == 0)
        {
            // The profile's own command had to produce one; the unit tests' report is only a default.
            return string.IsNullOrWhiteSpace(settings.Command)
                ? Result(GateKind.Coverage, GateStatus.NotConfigured, null, DateTime.UtcNow - started,
                    "No cobertura report: the unit tests did not collect coverage; set acceptance.tests.coverage.command in the profile.")
                : new GateResult(GateKind.Coverage, GateStatus.Failed, settings.Command, DateTime.UtcNow - started,
                    "The coverage command wrote no *.cobertura.xml under {results}.", [ExitCodeFailure], [ExitCodeFailure], [], [], Output: output);
        }

        var coverage = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var report in reports)
        {
            await using var stream = File.OpenRead(report);
            DiffCoverage.ParseCobertura(stream, workspace.Path, coverage);
        }

        var changed = await ChangedLinesAsync(workspace, run.BaseCommit, cancellationToken);
        var result = DiffCoverage.Compute(changed, coverage, path => !IsTestPath(path));
        var score = result.Percent;
        var status = score is null || score >= settings.MinNewLines ? GateStatus.Passed : GateStatus.Failed;
        var summary = score is null
            ? "No executable changed lines."
            : $"{result.Covered}/{result.Executable} new lines covered ({score:0.#}%, minimum {settings.MinNewLines}%)";
        var uncovered = result.Files.Where(f => f.ExecutableChangedLines > f.CoveredChangedLines).Select(f => f.Path).ToList();
        return new GateResult(GateKind.Coverage, status, settings.Command, DateTime.UtcNow - started, summary, uncovered, status == GateStatus.Failed ? uncovered : [], [], [],
            score, settings.MinNewLines, Output: output);
    }

    private async Task<GateResult> MutationAsync(TaskWorkspace workspace, PreparedEnvironment prepared, MutationGateSettings settings, string? defaultCommand, GateRun run, CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            return Result(GateKind.Mutation, GateStatus.Skipped, null, TimeSpan.Zero, "Turned off in the profile.");
        }

        var command = string.IsNullOrWhiteSpace(settings.Command) ? defaultCommand : settings.Command;
        if (command is null)
        {
            return Result(GateKind.Mutation, GateStatus.NotConfigured, null, TimeSpan.Zero, "No command: set acceptance.tests.mutation.command in the profile.");
        }

        var ran = await RunCommandAsync(workspace, prepared, GateKind.Mutation, command, run, null, "", cancellationToken);
        if (ran.Failed.Contains(TimedOut) || ran.Failed.Contains(NotStarted))
        {
            return new GateResult(GateKind.Mutation, GateStatus.Failed, command, ran.Duration, $"The mutation command {ran.Failed[0]}.",
                ran.Failed, ran.Failed, [], [], Output: ran.Output);
        }

        var report = Directory.EnumerateFiles(ResultsDirectory(workspace, GateKind.Mutation, ""), "mutation-report.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (report is null)
        {
            return new GateResult(GateKind.Mutation, GateStatus.Failed, command, ran.Duration,
                $"No mutation-report.json (exit code {ran.ExitCode}); the command must write Stryker's JSON report under {{results}}.",
                [ExitCodeFailure], [ExitCodeFailure], [], [], Output: ran.Output);
        }

        var changed = await ChangedLinesAsync(workspace, run.BaseCommit, cancellationToken);
        DiffMutationResult mutation;
        await using (var stream = File.OpenRead(report))
        {
            mutation = DiffMutationScore.Compute(stream, workspace.Path, changed);
        }

        var score = mutation.Percent;
        var status = score is null || score >= settings.MinScore ? GateStatus.Passed : GateStatus.Failed;
        var summary = score is null
            ? "No mutants on changed lines."
            : $"{mutation.Detected}/{mutation.Total} mutants on changed lines detected ({score:0.#}%, minimum {settings.MinScore}%)";
        var escaped = mutation.Escaped.Select(m => $"{m.Path}:{m.Line.ToString(CultureInfo.InvariantCulture)}").ToList();
        return new GateResult(GateKind.Mutation, status, command, ran.Duration, summary, escaped, status == GateStatus.Failed ? escaped : [], [], [],
            score, settings.MinScore, mutation.Escaped, ran.Output);
    }

    private sealed record CommandResult(int? ExitCode, TimeSpan Duration, bool HasResults, int Total, IReadOnlyList<string> Failed, IReadOnlySet<string> Passed, string Output);

    private async Task<CommandResult> RunCommandAsync(
        TaskWorkspace workspace, PreparedEnvironment prepared, GateKind kind, string command, GateRun run, string? filter, string suffix, CancellationToken cancellationToken)
    {
        var results = ResultsDirectory(workspace, kind, suffix);
        if (Directory.Exists(results))
        {
            Directory.Delete(results, recursive: true);
        }

        Directory.CreateDirectory(results);
        // Quoted for the shell, so nothing in a path or a test name is expanded.
        var expanded = command
            .Replace("{results}", environment.Quote(results), StringComparison.Ordinal)
            .Replace("{base}", run.BaseCommit, StringComparison.Ordinal)
            .Replace("{filter}", filter is null ? "" : "--filter " + environment.Quote(filter), StringComparison.Ordinal);
        var variables = new Dictionary<string, string?>(prepared.Variables)
        {
            ["FACTORY_RESULTS_DIR"] = results,
            ["FACTORY_BASE_COMMIT"] = run.BaseCommit,
            ["FACTORY_TEST_FILTER"] = filter ?? "",
        };
        var timeout = kind switch
        {
            GateKind.Integration => options.IntegrationTimeout,
            GateKind.Mutation => options.MutationTimeout,
            _ => options.TestTimeout,
        };
        var ran = await environment.RunAsync(workspace, expanded, variables, timeout, cancellationToken);

        var outcomes = kind == GateKind.Lint ? null : TestResults.Read(results);
        var failed = outcomes?.Where(o => !o.Passed).Select(o => o.Name).ToList() ?? [];
        var passed = outcomes?.Where(o => o.Passed).Select(o => o.Name).ToHashSet(StringComparer.Ordinal) ?? [];

        if (ran.TimedOut)
        {
            failed.Add(TimedOut);
        }
        else if (ran.ExitCode is null)
        {
            failed.Add(NotStarted);
        }
        else if (!ran.Succeeded && failed.Count == 0)
        {
            // A non-zero exit without failed tests (a test project that did not build, a crashed runner) still fails.
            failed.Add(ExitCodeFailure);
        }

        return new CommandResult(ran.ExitCode, ran.Duration, outcomes is not null, outcomes?.Count ?? 0, failed, passed, ran.Output);
    }

    private async Task<Dictionary<string, SortedSet<int>>> ChangedLinesAsync(TaskWorkspace workspace, string baseCommit, CancellationToken cancellationToken) =>
        DiffCoverage.ParseUnifiedDiff(await workspaces.DiffAsync(workspace, baseCommit, null, 0, cancellationToken));

    private static string ResultsDirectory(TaskWorkspace workspace, GateKind kind, string suffix) =>
        Path.Combine(workspace.Path, WorkspaceManager.RunFolder, "results", Name(kind) + suffix);

    /// <summary>Tests are not measured for their own coverage.</summary>
    private static bool IsTestPath(string path) =>
        path.Split('/').Any(segment =>
            segment.Equals("test", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("tests", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".Test", StringComparison.OrdinalIgnoreCase));

    private static GateSettings Settings(TestGates settings, GateKind kind) => kind switch
    {
        GateKind.Unit => settings.Unit,
        GateKind.Integration => settings.Integration,
        GateKind.Property => settings.Property,
        GateKind.Lint => settings.Lint,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static GateResult Result(GateKind kind, GateStatus status, string? command, TimeSpan duration, string summary, string output = "") =>
        new(kind, status, command, duration, summary, [], [], [], [], Output: output);

    public static string Name(GateKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>Backslash before the characters a dotnet test filter treats as syntax.</summary>
    private static string EscapeFilter(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~')
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }
}
