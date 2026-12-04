using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Verification.Gates;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Verification.Acceptance;

public enum AcceptanceRunResult
{
    Passed,

    /// <summary>A gate failed or the build broke: the task goes to a fix, or to a human after the last one.</summary>
    Failed,

    /// <summary>The acceptance could not run (no build command, test services down): the step is retried, then the task stops.</summary>
    Error,

    /// <summary>The worker lost the step (lease taken, task cancelled).</summary>
    Lost,
}

public sealed record AcceptanceRunnerOptions
{
    /// <summary>Lease of a claimed step; heartbeats go three times per lease.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(45);
}

/// <summary>
/// The acceptance step (ADR-0011, ADR-0008): prepares the task's worktree, takes the baseline of its base commit, runs
/// the gates and decides. A pass moves the task on; a failure sends it to a fix with this report in the fix's context
/// package, and after the profile's last fix to a human — the route (T-004) counts the fixes. The report is stored for
/// every run, with its verdict.
/// </summary>
/// <remarks>
/// The first acceptance runs every gate. A fix runs the integration tests that failed last time (plus the profile's
/// fix_filter); when the fix passes, the integration tests run once more in full before the task moves on to release.
/// </remarks>
public sealed partial class AcceptanceRunner(
    StepWorkspaces stepWorkspaces,
    StepBroker broker,
    TaskRepository tasks,
    HumanActionRepository steps,
    ProjectRepository projects,
    ProfileRepository profiles,
    AcceptanceReportRepository reports,
    WorkspaceManager workspaces,
    AcceptanceEnvironment environment,
    TestServices services,
    Baselines baselines,
    AcceptanceGates gates,
    ISecurityScanners scanners,
    DotnetSca dotnetSca,
    AcceptanceRunnerOptions options,
    ILogger<AcceptanceRunner> logger)
{
    public async Task<AcceptanceRunResult> RunAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken)
    {
        // The lease is kept from the claim on: preparing the worktree can wait for a busy repository.
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lease = StepLease.KeepAsync(broker, claim, worker, options.Lease, lost);
        try
        {
            await using var prepared = await stepWorkspaces.PrepareAsync(claim, worker, lost.Token);
            if (prepared is null)
            {
                return AcceptanceRunResult.Lost;
            }

            var task = await tasks.GetAsync(claim.TaskId, lost.Token) ?? throw new InvalidOperationException($"Task {claim.TaskId} is gone.");
            var project = await projects.GetAsync(task.ProjectId, lost.Token) ?? throw new InvalidOperationException($"Project {task.ProjectId} is gone.");
            var profile = await LoadProfileAsync(task.ProjectId, claim.ProfileVersion, lost.Token);
            var workspace = prepared.Workspace;
            var baseCommit = task.BaseCommit ?? workspace.BaseCommit;
            var iteration = await reports.IterationOfAsync(task.Id, claim.StepRunId, lost.Token);
            var head = await workspaces.HeadAsync(workspace, lost.Token);

            AcceptanceReport report;
            try
            {
                report = await AcceptAsync(task, project, profile, workspace, baseCommit, head, iteration, claim.StepRunId, lost.Token);
            }
            catch (ScannerException e)
            {
                // A scanner that cannot run (image, registry, network) is not the code's fault: retry the step.
                LogScannerFailed(task.Id, e.Message);
                return await broker.FailAsync(claim, worker, $"acceptance could not run: {e.Message}", cancellationToken)
                    ? AcceptanceRunResult.Error
                    : AcceptanceRunResult.Lost;
            }

            LogDecided(task.Id, iteration, report.Passed, report.Summary);

            // The environment could not be prepared for reasons a code fix does not reach: retry the step instead.
            if (report.Preparation.Status is PreparationStatus.NotConfigured or PreparationStatus.ServicesFailed)
            {
                return await broker.FailAsync(claim, worker, $"acceptance could not run: {report.Summary}", cancellationToken)
                    ? AcceptanceRunResult.Error
                    : AcceptanceRunResult.Lost;
            }

            var result = new JsonObject
            {
                ["passed"] = report.Passed,
                ["iteration"] = iteration,
                ["commit"] = head,
                ["summary"] = report.Summary,
            };
            // The report is written with the step's result, only while this worker still owns the step.
            var json = report.ToJson();
            return await broker.CompleteAsync(
                claim, worker, report.Passed ? StepVerdict.Pass : StepVerdict.Fail, result.ToJsonString(),
                (connection, transaction, token) => AcceptanceReportRepository.SaveAsync(connection, transaction, task.Id, claim.StepRunId, iteration, head,
                    report.Passed, (decimal?)report.Coverage, (decimal?)report.MutationScore, json, token),
                cancellationToken)
                ? report.Passed ? AcceptanceRunResult.Passed : AcceptanceRunResult.Failed
                : AcceptanceRunResult.Lost;
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return AcceptanceRunResult.Lost;
        }
        finally
        {
            await lost.CancelAsync();
            await lease;
        }
    }

    private async Task<AcceptanceReport> AcceptAsync(
        FactoryTask task, Project project, FactoryProfile profile, TaskWorkspace workspace, string baseCommit, string head, int iteration, long stepRunId,
        CancellationToken cancellationToken)
    {
        // The baseline first: it prepares its own worktree and services, which should not run next to the task's.
        var baseline = await baselines.GetAsync(project, task.Id, profile, baseCommit, cancellationToken);

        // Security gates first, on the worktree as committed: restore, build and tests can rewrite tracked files, and
        // the scanners must see what will be pushed. They report after the test gates.
        var security = await scanners.RunAsync(workspace, baseCommit, profile.Acceptance.Security, cancellationToken);

        var runs = await steps.ListStepRunsAsync(task.Id, cancellationToken);
        List<GateResult> results;
        PreparedEnvironment preparation;
        await using (var prepared = await environment.PrepareAsync(workspace, profile.Environment, services.ProjectName(task.Id), cancellationToken))
        {
            preparation = prepared;
            security = await DotnetScaAsync(workspace, prepared, profile, baseCommit, baseline, security, cancellationToken);
            if (prepared.Status != PreparationStatus.Ready)
            {
                return new AcceptanceReport(iteration, head, baseCommit, prepared, baseline, security);
            }

            // The route leaves the fix before acceptance; the task's fix count says this acceptance checks a fix.
            var fix = task.FixCount > 0;
            var failedIntegration = fix ? await PreviousIntegrationFailuresAsync(task.Id, stepRunId, cancellationToken) : null;
            var tests = profile.Acceptance.Tests;
            results = (await gates.RunAsync(workspace, prepared, tests,
                new GateRun(fix ? GatePurpose.Fix : GatePurpose.Acceptance, baseCommit, baseline, failedIntegration), cancellationToken)).ToList();

            // A fix ran only some integration tests; before release they all run once (ADR-0011).
            var integration = results.FindIndex(r => r.Kind == GateKind.Integration);
            if (fix && integration >= 0 && results[integration].Status is GateStatus.Passed or GateStatus.Skipped
                && tests.Integration.Enabled && results.All(r => r.Status != GateStatus.Failed))
            {
                var full = await gates.RunAsync(workspace, prepared, tests, new GateRun(GatePurpose.Release, baseCommit, baseline, Only: [GateKind.Integration]), cancellationToken);
                if (full.Count == 1)
                {
                    results[integration] = full[0];
                }
            }
        }

        // The tests and the checks themselves must be left alone (T-043): after the test gates, which list the tests.
        // Only the current attempt's declarations: a restart resets the branch, and what an earlier attempt declared is gone with it.
        var attemptStart = (await tasks.ListEventsAsync(task.Id, cancellationToken))
            .Where(e => e.Kind == "resolve_stop" && e.DetailJson is not null)
            .Select(e => JsonNode.Parse(e.DetailJson!)?["after_step_run"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : 0)
            .DefaultIfEmpty(0)
            .Max();
        var declared = RemovedTest.FromResults(runs
            .Where(r => r.Id > attemptStart && r.Step == StepRef.Implement && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null)
            .Select(r => r.ResultJson!));
        results.Add(await TestIntegrity.RunAsync(workspaces, workspace, baseCommit, baseline, results, declared, cancellationToken));

        // A bug fix proves itself with a test that fails before it (T-043), on the base commit with the change's tests,
        // after the task's own services are down. Only when the test gates passed: a failing change goes to a fix anyway.
        if (IsBugfix(runs))
        {
            results.Add(results.Any(r => r.Kind is GateKind.Unit or GateKind.Integration or GateKind.Property && r.Status == GateStatus.Failed)
                ? new GateResult(GateKind.Regression, GateStatus.Skipped, null, TimeSpan.Zero, "Not run: the test gates failed.", [], [], [], [])
                : await baselines.ProveFixAsync(project, task.Id, profile, workspace, baseCommit, baseline, results, cancellationToken));
        }

        results.AddRange(security);
        return new AcceptanceReport(iteration, head, baseCommit, preparation, baseline, results);
    }

    /// <summary>
    /// The SCA gate of a .NET repository (T-042): <c>dotnet list package</c> after the task's restore against the
    /// baseline's vulnerabilities, with the OSV-Scanner result of other ecosystems folded in. Throws
    /// <see cref="ScannerException"/> when the command cannot tell, here or on the base commit: the step is retried.
    /// </summary>
    private async Task<IReadOnlyList<GateResult>> DotnetScaAsync(
        TaskWorkspace workspace, PreparedEnvironment prepared, FactoryProfile profile, string baseCommit, Baseline baseline, IReadOnlyList<GateResult> security,
        CancellationToken cancellationToken)
    {
        // A failed restore goes to a fix anyway; the packages it could not read are not known.
        if (!profile.Acceptance.Security.Sca.Enabled || prepared.Status == PreparationStatus.RestoreFailed || !DotnetSca.Applies(workspace.Path))
        {
            return security;
        }

        if (baseline.ScaError is { } error)
        {
            throw new ScannerException("dotnet list package on the base commit: " + error);
        }

        var report = await dotnetSca.RunAsync(workspace.Path, prepared.Variables, prepared.Secrets, cancellationToken);
        var nugetChanged = (await workspaces.TouchedPathsAsync(workspace, baseCommit, cancellationToken)).Any(DotnetSca.IsNuGetFile);
        var osv = security.FirstOrDefault(r => r.Kind == GateKind.Sca);
        var gate = DotnetSca.Gate(report, baseline.Vulnerabilities, nugetChanged, osv);
        return osv is null ? [.. security, gate] : [.. security.Select(r => r.Kind == GateKind.Sca ? gate : r)];
    }

    /// <summary>Whether the approved plan says the task fixes a bug (<c>bugfix</c>, T-043).</summary>
    public static bool IsBugfix(IEnumerable<StepRun> runs) =>
        runs.LastOrDefault(r => r.Step == StepRef.Planning && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null) is { } plan
        && JsonNode.Parse(plan.ResultJson!)?["bugfix"] is JsonValue flag && flag.TryGetValue<bool>(out var bugfix) && bugfix;


    /// <summary>The integration tests the previous acceptance run of the task reported failing.</summary>
    private async Task<IReadOnlyCollection<string>> PreviousIntegrationFailuresAsync(long taskId, long stepRunId, CancellationToken cancellationToken)
    {
        var previous = (await reports.ListAsync(taskId, cancellationToken)).LastOrDefault(r => r.StepRunId < stepRunId);
        if (previous is null)
        {
            return [];
        }

        using var document = JsonDocument.Parse(previous.ReportJson);
        if (!document.RootElement.TryGetProperty("gates", out var gateList))
        {
            return [];
        }

        foreach (var gate in gateList.EnumerateArray())
        {
            if (gate.GetProperty("kind").GetString() == AcceptanceGates.Name(GateKind.Integration))
            {
                // The list is capped in the report: past the cap the fix runs the whole suite.
                if (gate.TryGetProperty("failed_total", out _))
                {
                    return [AcceptanceGates.ExitCodeFailure];
                }

                return [.. gate.GetProperty("failed").EnumerateArray().Select(f => f.GetString()!)];
            }
        }

        return [];
    }

    private async Task<FactoryProfile> LoadProfileAsync(long projectId, int version, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetVersionAsync(projectId, version, cancellationToken)
            ?? throw new InvalidOperationException($"Project {projectId} has no profile version {version}.");
        return ProfileLoader.FromJson(stored.ProfileJson).Profile
            ?? throw new InvalidOperationException($"Stored profile {version} of project {projectId} is invalid.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acceptance of task {TaskId} could not run its security scanners: {Error}")]
    private partial void LogScannerFailed(long taskId, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Acceptance of task {TaskId}, run {Iteration}: passed {Passed}. {Summary}")]
    private partial void LogDecided(long taskId, int iteration, bool passed, string summary);
}

public sealed record AcceptanceWorkerOptions
{
    /// <summary>Off in tests that only need the API (<c>Factory:Acceptance:Enabled</c>).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Acceptance runs at once on this machine; each builds and tests a whole project.</summary>
    public int Concurrency { get; init; } = 1;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>The Verification loop: claims acceptance steps and runs them.</summary>
public sealed partial class AcceptanceWorker(AcceptanceRunner runner, StepBroker broker, AcceptanceWorkerOptions options, ILogger<AcceptanceWorker> logger) : BackgroundService
{
    private static readonly Executor[] Executors = [Executor.Tool];

    private static readonly StepKind[] Kinds = [StepKind.Acceptance];

    private readonly string _id = $"{Environment.MachineName}-acceptance-{Guid.NewGuid().ToString("N")[..6]}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        await Task.WhenAll(Enumerable.Range(1, options.Concurrency).Select(slot => RunSlotAsync($"{_id}-{slot}", stoppingToken)));
    }

    private async Task RunSlotAsync(string worker, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimedStep? claim = null;
            try
            {
                claim = await broker.ClaimAsync(worker, Executors, Kinds, stoppingToken);
                if (claim is null)
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                    continue;
                }

                var result = await runner.RunAsync(claim, worker, stoppingToken);
                LogFinished(worker, claim.TaskId, result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogCrashed(e, worker);
                if (claim is not null)
                {
                    try
                    {
                        await broker.FailAsync(claim, worker, $"{e.GetType().Name}: {e.Message}", CancellationToken.None);
                    }
                    catch (Exception failError)
                    {
                        // The lease expires and the step is retried anyway.
                        LogCrashed(failError, worker);
                    }
                }

                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} finished acceptance of task {TaskId}: {Result}")]
    private partial void LogFinished(string worker, long taskId, AcceptanceRunResult result);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Worker} failed to run an acceptance step")]
    private partial void LogCrashed(Exception exception, string worker);
}

public static class AcceptanceServiceCollectionExtensions
{
    /// <summary>The acceptance step runner and its worker; needs Factory DB, the queue, the workspaces and verification registered.</summary>
    public static IServiceCollection AddFactoryAcceptance(this IServiceCollection services, Func<IServiceProvider, AcceptanceRunnerOptions> runner, AcceptanceWorkerOptions? worker = null)
    {
        services.AddSingleton(runner);
        services.AddSingleton(worker ?? new AcceptanceWorkerOptions());
        services.AddSingleton<ProfileRepository>();
        services.AddSingleton<AcceptanceReportRepository>();
        services.TryAddSingleton<HumanActionRepository>();

        services.AddSingleton<AcceptanceRunner>();
        services.AddHostedService<AcceptanceWorker>();
        return services;
    }
}
