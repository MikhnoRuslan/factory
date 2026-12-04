using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Variables;
using Factory.Workspace;

namespace Factory.Verification.Gates;

/// <summary>A run of the test gates on a base commit: how its environment was prepared and what each gate said.</summary>
public sealed record BaselineRun(Baseline Baseline, PreparationStatus Preparation, string? PreparationError, IReadOnlyList<GateResult> Gates);

/// <summary>
/// The baseline of a base commit (ADR-0011, PoC-4): the test gates on a clean worktree of that commit, so failures that
/// were there before the task do not block it. Cached per commit, per the profile's environment and gate settings
/// and per the project's variables (another command or value gives other failures), in <c>&lt;DataDirectory&gt;/baselines/</c>. The same run on the default
/// branch is the dry run of acceptance when a project is connected. A baseline whose environment could not be
/// prepared is not cached.
/// </summary>
public sealed class Baselines(
    VerificationOptions options, WorkspaceManager workspaces, AcceptanceEnvironment environment, TestServices services, AcceptanceGates gates,
    ProjectVariableRepository? projectVariables = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly DotnetSca _dotnet = new(options);

    /// <summary>The cached baseline, or a new run of it. <paramref name="taskId"/> labels the run's test services.</summary>
    public async Task<Baseline> GetAsync(Project project, long taskId, FactoryProfile profile, string commit, CancellationToken cancellationToken = default)
    {
        if (await ReadAsync(project.Id, commit, profile, cancellationToken) is { } cached)
        {
            return cached;
        }

        await using var baseLock = await workspaces.LockBaseAsync(project.Id, commit, options.BaselineLockTimeout, cancellationToken);

        // Another task with the same base may have computed it while this one waited.
        return await ReadAsync(project.Id, commit, profile, cancellationToken)
            ?? (await RunLockedAsync(project, taskId, profile, commit, cancellationToken)).Baseline;
    }

    /// <summary>Runs the gates on <paramref name="commit"/> now, whatever is cached, and caches the result (the dry run).</summary>
    public async Task<BaselineRun> RunAsync(Project project, long taskId, FactoryProfile profile, string commit, CancellationToken cancellationToken = default)
    {
        await using var baseLock = await workspaces.LockBaseAsync(project.Id, commit, options.BaselineLockTimeout, cancellationToken);
        return await RunLockedAsync(project, taskId, profile, commit, cancellationToken);
    }

    private async Task<BaselineRun> RunLockedAsync(Project project, long taskId, FactoryProfile profile, string commit, CancellationToken cancellationToken)
    {
        try
        {
            var workspace = await workspaces.EnsureBaseAsync(project.Id, project.RepoUrl, commit, cancellationToken) with { TaskId = taskId };
            // Read once: the run and its cache key use the same variables, even when they change meanwhile.
            var variables = await VariablesAsync(project.Id, cancellationToken);
            await using var prepared = await environment.PrepareAsync(
                workspace, profile.Environment, services.ProjectName(taskId, "baseline"), variables, cancellationToken);
            var (vulnerabilities, scaError) = await VulnerabilitiesAsync(workspace, prepared, profile, cancellationToken);
            BaselineRun run;
            if (prepared.Status != PreparationStatus.Ready)
            {
                // A base commit that does not build gives no failures to compare with: the report says why.
                run = new BaselineRun(
                    new Baseline(commit, new Dictionary<GateKind, IReadOnlyList<string>>(), prepared.Error, Vulnerabilities: vulnerabilities, ScaError: scaError),
                    prepared.Status, prepared.Error, []);
            }
            else
            {
                var results = await gates.RunAsync(workspace, prepared, profile.Acceptance.Tests, new GateRun(GatePurpose.Baseline, commit), cancellationToken);
                run = new BaselineRun(
                    new Baseline(commit, AcceptanceGates.Failures(results), Tests: AcceptanceGates.TestsRan(results), Skipped: AcceptanceGates.TestsSkipped(results),
                        Vulnerabilities: vulnerabilities, ScaError: scaError),
                    prepared.Status, null, results);
            }

            // A baseline without results (the engine was down, a restore hit the network, no vulnerability source) is
            // not kept: the next task tries again instead of being compared with nothing.
            if (run.Baseline.Error is null && run.Baseline.ScaError is null)
            {
                await WriteAsync(project.Id, profile, variables, run.Baseline, cancellationToken);
            }

            return run;
        }
        finally
        {
            await workspaces.RemoveBaseAsync(project.Id, commit, CancellationToken.None);
        }
    }

    /// <summary>
    /// The NuGet vulnerabilities of the base commit (T-042) when the profile's SCA gate is on: <c>dotnet list package</c>
    /// after the baseline's restore in a .NET repository, none in another one, unknown when restore failed.
    /// </summary>
    private async Task<(IReadOnlyList<string>? Keys, string? Error)> VulnerabilitiesAsync(
        TaskWorkspace workspace, PreparedEnvironment prepared, FactoryProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.Acceptance.Security.Sca.Enabled)
        {
            return (null, null);
        }

        if (!DotnetSca.Applies(workspace.Path))
        {
            return ([], null);
        }

        if (prepared.Status == PreparationStatus.RestoreFailed)
        {
            return (null, null);
        }

        try
        {
            var report = await _dotnet.RunAsync(workspace.Path, prepared.Variables, prepared.Secrets, cancellationToken);
            return ([.. report.Vulnerabilities.Select(v => v.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], null);
        }
        catch (ScannerException e)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// The proof of a bug fix (T-043): the test files the change adds or changes are copied into a clean worktree of the
    /// base commit, which is built and tested like a baseline (never cached); <see cref="BugfixProof"/> decides.
    /// </summary>
    /// <param name="head">The change's worktree.</param>
    /// <param name="headGates">The test gates of the change, which say what passes with it.</param>
    public async Task<GateResult> ProveFixAsync(
        Project project, long taskId, FactoryProfile profile, TaskWorkspace head, string baseCommit, Baseline? baseline, IReadOnlyList<GateResult> headGates,
        CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;
        var blocking = profile.Acceptance.BugfixProof.Blocking;
        var testFiles = (await workspaces.ChangedFilesAsync(head, baseCommit, cancellationToken)).Where(BugfixProof.IsTestFile).ToList();
        if (testFiles.Count == 0)
        {
            return BugfixProof.Judge(headGates, null, baseline, 0, null, blocking, DateTime.UtcNow - started);
        }

        await using var baseLock = await workspaces.LockBaseAsync(project.Id, baseCommit, options.BaselineLockTimeout, cancellationToken);
        try
        {
            var workspace = await workspaces.EnsureBaseAsync(project.Id, project.RepoUrl, baseCommit, cancellationToken) with { TaskId = taskId };
            foreach (var file in testFiles)
            {
                var from = Path.Combine(head.Path, file.Replace('/', Path.DirectorySeparatorChar));
                // A link could bring a file from outside the worktree: only regular files are copied.
                if (!File.Exists(from) || File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var to = Path.Combine(workspace.Path, file.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A file where the change has a folder (or the other way round): the base cannot take the change's tests.
                    return BugfixProof.Judge(headGates, null, baseline, testFiles.Count, $"{file} could not be copied: {e.Message}", blocking, DateTime.UtcNow - started);
                }
            }

            await using var prepared = await environment.PrepareAsync(workspace, profile.Environment, services.ProjectName(taskId, "bugfix"), cancellationToken);
            if (prepared.Status != PreparationStatus.Ready)
            {
                return BugfixProof.Judge(headGates, null, baseline, testFiles.Count, prepared.Error ?? prepared.Status.ToString(), blocking, DateTime.UtcNow - started);
            }

            var results = await gates.RunAsync(workspace, prepared, profile.Acceptance.Tests,
                new GateRun(GatePurpose.Baseline, baseCommit, Only: [GateKind.Unit, GateKind.Integration, GateKind.Property]), cancellationToken);
            return BugfixProof.Judge(headGates, results, baseline, testFiles.Count, null, blocking, DateTime.UtcNow - started);
        }
        finally
        {
            await workspaces.RemoveBaseAsync(project.Id, baseCommit, CancellationToken.None);
        }
    }

    private async Task<Baseline?> ReadAsync(long projectId, string commit, FactoryProfile profile, CancellationToken cancellationToken)
    {
        var path = CachePath(projectId, commit, profile, await VariablesAsync(projectId, cancellationToken));
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var stored = await JsonSerializer.DeserializeAsync<StoredBaseline>(stream, Json, cancellationToken);
            // An entry from before the integrity gate (T-043) does not list the tests, and one taken with the SCA gate
            // off or from before T-042 not the vulnerabilities: it is computed again.
            return stored?.Tests is null || stored.Skipped is null || (profile.Acceptance.Security.Sca.Enabled && stored.Vulnerabilities is null) ? null : new Baseline(
                stored.Commit,
                Lists(stored.Failures),
                stored.Error,
                Lists(stored.Tests),
                Lists(stored.Skipped),
                stored.Vulnerabilities);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or IOException)
        {
            // A damaged cache entry is computed again.
            return null;
        }
    }

    private async Task WriteAsync(long projectId, FactoryProfile profile, IReadOnlyList<ProjectVariable> variables, Baseline baseline, CancellationToken cancellationToken)
    {
        var path = CachePath(projectId, baseline.Commit, profile, variables);
        if (path is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stored = new StoredBaseline(baseline.Commit, Stored(baseline.Failures), baseline.Error, Stored(baseline.Tests), Stored(baseline.Skipped),
            baseline.Vulnerabilities?.ToList());
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(stored, Json), cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>One file per project, commit, settings and variables; no cache without a data folder.</summary>
    private string? CachePath(long projectId, string commit, FactoryProfile profile, IReadOnlyList<ProjectVariable> variables)
    {
        if (options.DataDirectory is null)
        {
            return null;
        }

        // Without variables the key stays what it was before they existed: cached baselines remain valid. With them,
        // a keyed digest: the file name says nothing about the values.
        var settings = variables.Count == 0 || projectVariables is null
            ? JsonSerializer.Serialize(new { profile.Environment, profile.Acceptance.Tests })
            : JsonSerializer.Serialize(new { profile.Environment, profile.Acceptance.Tests, Variables = projectVariables.Fingerprint(variables) });
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(settings)))[..12];
        return Path.Combine(options.DataDirectory, "baselines", projectId.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{commit}-{key}.json");
    }

    private async Task<IReadOnlyList<ProjectVariable>> VariablesAsync(long projectId, CancellationToken cancellationToken) =>
        projectVariables is null ? [] : await projectVariables.ValuesAsync(projectId, cancellationToken);

    private static Dictionary<GateKind, IReadOnlyList<string>> Lists(Dictionary<string, List<string>> stored) =>
        stored.ToDictionary(f => Enum.Parse<GateKind>(f.Key, ignoreCase: true), f => (IReadOnlyList<string>)f.Value);

    private static Dictionary<string, List<string>> Stored(IReadOnlyDictionary<GateKind, IReadOnlyList<string>>? lists) =>
        (lists ?? new Dictionary<GateKind, IReadOnlyList<string>>()).ToDictionary(f => AcceptanceGates.Name(f.Key), f => f.Value.ToList());

    private sealed record StoredBaseline(
        string Commit, Dictionary<string, List<string>> Failures, string? Error,
        Dictionary<string, List<string>>? Tests = null, Dictionary<string, List<string>>? Skipped = null, List<string>? Vulnerabilities = null);
}
