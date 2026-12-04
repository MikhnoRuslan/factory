using System.Text.Json;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;
using Factory.Verification.Acceptance;
using Factory.Verification.Gates;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.Verification.Tests.Acceptance;

/// <summary>
/// The acceptance step on Factory DB (T-018): a pass moves the task to release, a new failure sends it to a fix with
/// the report in the fix's context, a failure of the base commit does not, and after the last fix the task stops.
/// </summary>
public sealed class AcceptanceRunnerTests(PostgresFixture postgres) : IAsyncLifetime
{
    /// <summary>
    /// Unit tests of the project: T.Ok passes, the names in failing.txt (if any) fail; the names in the test file
    /// tests/cases.txt pass only where fixed.txt (the "fix" of a bug) exists.
    /// </summary>
    private const string UnitScript = """
        param([string]$Results)
        $list = @()
        if (Test-Path failing.txt) { $list = @((Get-Content failing.txt -Raw).Trim() -split ',' | Where-Object { $_ }) }
        $cases = @("<testcase classname='T' name='Ok' />")
        foreach ($n in $list) { $cases += "<testcase classname='T' name='$n'><failure /></testcase>" }
        $bug = $false
        if (Test-Path tests/cases.txt) {
          foreach ($n in @((Get-Content tests/cases.txt -Raw).Trim() -split ',' | Where-Object { $_ })) {
            if (Test-Path fixed.txt) { $cases += "<testcase classname='T' name='$n' />" } else { $cases += "<testcase classname='T' name='$n'><failure /></testcase>"; $bug = $true }
          }
        }
        Set-Content -Path (Join-Path $Results 'junit.xml') -Value "<testsuite>$($cases -join '')</testsuite>"
        if ($list.Count -gt 0 -or $bug) { exit 1 }
        """;

    private const string BugfixPlan = """{"summary":"Fix totals","steps":["a"],"files":["fixed.txt"],"risks":[],"bugfix":true,"split":null,"learnings":[],"memory_cited":[]}""";

    /// <summary>Integration tests: T.IntOk passes, the names in failing-int.txt fail; each run logs the filter it got.</summary>
    private const string IntegrationScript = """
        param([string]$Results, [string]$Log)
        Add-Content -Path $Log -Value "[$env:FACTORY_TEST_FILTER]"
        $list = @()
        if (Test-Path failing-int.txt) { $list = @((Get-Content failing-int.txt -Raw).Trim() -split ',' | Where-Object { $_ }) }
        $cases = @("<testcase classname='T' name='IntOk' />")
        foreach ($n in $list) { $cases += "<testcase classname='T' name='$n'><failure /></testcase>" }
        Set-Content -Path (Join-Path $Results 'junit.xml') -Value "<testsuite>$($cases -join '')</testsuite>"
        if ($list.Count -gt 0) { exit 1 }
        """;

    private static readonly Executor[] Agents = [Executor.Claude, Executor.Codex];

    private readonly GitRunner _git = new();
    private string _root = null!;
    private string _origin = null!;
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private ProjectRepository _projects = null!;
    private HumanActionRepository _actions = null!;
    private AcceptanceReportRepository _reports = null!;
    private StepWorkspaces _steps = null!;
    private WorkspaceManager _workspaces = null!;
    private AcceptanceRunner _runner = null!;
    private string? _plan;
    private readonly FakeScanners _scanners = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "factory-acc-" + Guid.NewGuid().ToString("N")[..8]);
        _origin = await CreateOriginAsync();
        _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var queue = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(30) };
        var cache = new ProfileCache();
        _broker = new StepBroker(_db, cache, queue);
        _engine = new TaskEngine(_db, cache, queue);
        _tasks = new TaskRepository(_db);
        _projects = new ProjectRepository(_db);
        _actions = new HumanActionRepository(_db);
        _reports = new AcceptanceReportRepository(_db);
        _workspaces = new WorkspaceManager(new WorkspaceOptions { Root = Path.Combine(_root, "factory") });
        _steps = new StepWorkspaces(_workspaces, _broker, _tasks, _projects);

        var options = new VerificationOptions { Instance = "t" + Guid.NewGuid().ToString("N")[..8], DockerHost = "unix:///tmp/none.sock", DataDirectory = Path.Combine(_root, "data") };
        var services = new TestServices(options, NullLogger<TestServices>.Instance);
        var environment = new AcceptanceEnvironment(options, services, NullLogger<AcceptanceEnvironment>.Instance);
        var gates = new AcceptanceGates(options, environment, _workspaces);
        _runner = new AcceptanceRunner(
            _steps, _broker, _tasks, _actions, _projects, new ProfileRepository(_db), _reports, _workspaces, environment, services,
            new Baselines(options, _workspaces, environment, services, gates), gates, _scanners, new DotnetSca(options), new AcceptanceRunnerOptions { Lease = queue.Lease },
            NullLogger<AcceptanceRunner>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }
    }

    [Fact]
    public async Task Passing_acceptance_stores_the_report_and_moves_the_task_on_to_the_security_review()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync());

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        var report = Assert.Single(await _reports.ListAsync(id, Ct));
        Assert.Equal((0, true), (report.Iteration, report.Passed));
        using var json = JsonDocument.Parse(report.ReportJson);
        Assert.Contains("### Acceptance passed (run 1)", json.RootElement.GetProperty("markdown").GetString(), StringComparison.Ordinal);
        Assert.Equal(StepKind.SecurityReview, (await _actions.ListStepRunsAsync(id, Ct))[^1].Step.Kind);
        Assert.Equal("sast", json.RootElement.GetProperty("gates").EnumerateArray().Last().GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_blocking_security_finding_fails_acceptance_and_its_findings_go_to_the_fix()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync());
        var finding = new SecurityFinding("generic-api-key", Severity.High, "A key in the code.", "src/a.cs", 3, Blocking: true);
        _scanners.Results = [new GateResult(GateKind.Secrets, GateStatus.Failed, null, TimeSpan.FromSeconds(1), "1 secret in the change.",
            [finding.Label], [finding.Label], [], [], Findings: [finding])];

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        Assert.Equal((StepKind.Implement, 1), ((await _actions.ListStepRunsAsync(id, Ct))[^1].Step.Kind, (await _actions.ListStepRunsAsync(id, Ct))[^1].Fix));
        using var json = JsonDocument.Parse((await new AgentRunRepository(_db).LatestAcceptanceReportAsync(id, cancellationToken: Ct))!);
        var secrets = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "secrets");
        var stored = Assert.Single(secrets.GetProperty("findings").EnumerateArray());
        Assert.Equal(("generic-api-key", "high", "src/a.cs", 3, true), (stored.GetProperty("rule").GetString(), stored.GetProperty("severity").GetString(),
            stored.GetProperty("path").GetString(), stored.GetProperty("line").GetInt32(), stored.GetProperty("blocking").GetBoolean()));
    }

    [Fact]
    public async Task A_scanner_that_cannot_run_retries_the_step_instead_of_a_fix()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync());
        _scanners.Error = "semgrep exited with 2: no network";

        Assert.Equal(AcceptanceRunResult.Error, await RunAcceptanceAsync());

        var step = (await _actions.ListStepRunsAsync(id, Ct))[^1];
        Assert.Equal((StepKind.Acceptance, StepRunStatus.Queued), (step.Step.Kind, step.Status));
        Assert.Equal(0, (await _tasks.GetAsync(id, Ct))!.FixCount);
        Assert.Empty(await _reports.ListAsync(id, Ct));
    }

    [Fact]
    public async Task New_failure_sends_the_task_to_a_fix_with_the_report_in_its_context()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(), failing: "Export");

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        var next = (await _actions.ListStepRunsAsync(id, Ct))[^1];
        Assert.Equal((StepKind.Implement, 1), (next.Step.Kind, next.Fix));
        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal((1, true), (task.FixCount, task.InFix));

        // What the fix's context package reads (T-008).
        var forFix = await new AgentRunRepository(_db).LatestAcceptanceReportAsync(id, cancellationToken: Ct);
        using var json = JsonDocument.Parse(forFix!);
        var unit = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "unit");
        Assert.Equal(("failed", "T.Export"), (unit.GetProperty("status").GetString(), unit.GetProperty("new_failures")[0].GetString()));
        Assert.False(json.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task Failure_the_base_commit_has_too_does_not_block()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(), failing: "Legacy", baseFailing: "Legacy");

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var unit = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "unit");
        Assert.Equal("T.Legacy", unit.GetProperty("known_failures")[0].GetString());
    }

    [Fact]
    public async Task Deleting_a_test_that_failed_on_the_base_commit_fails_the_integrity_gate()
    {
        // The base commit has T.Legacy failing; the agent "fixes" it by making the test go away.
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(), baseFailing: "Legacy", deleteBaseFailing: true);

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var gates = json.RootElement.GetProperty("gates").EnumerateArray().ToList();
        Assert.Equal("passed", gates.Single(g => g.GetProperty("kind").GetString() == "unit").GetProperty("status").GetString());
        var integrity = gates.Single(g => g.GetProperty("kind").GetString() == "integrity");
        Assert.Equal("failed", integrity.GetProperty("status").GetString());
        var finding = Assert.Single(integrity.GetProperty("findings").EnumerateArray());
        Assert.Equal("missing_test", finding.GetProperty("rule").GetString());
        Assert.Contains("`T.Legacy`", finding.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("integrity", json.RootElement.GetProperty("summary").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_workflow_fails_the_integrity_gate()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(), extraFile: ".github/workflows/ci.yml");

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var integrity = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "integrity");
        Assert.Equal(".github/workflows/ci.yml", Assert.Single(integrity.GetProperty("findings").EnumerateArray()).GetProperty("path").GetString());
    }

    [Fact]
    public async Task A_bug_fix_whose_new_test_fails_on_the_base_commit_is_proven()
    {
        _plan = BugfixPlan;
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(), extraFile: "tests/cases.txt", extraContent: "Bug", fixedFile: true);

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var proof = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "regression");
        Assert.Equal("passed", proof.GetProperty("status").GetString());
        Assert.Equal("T.Bug", Assert.Single(proof.GetProperty("proving_tests").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData(false, "passed")]
    [InlineData(true, "failed")]
    public async Task A_bug_fix_whose_tests_pass_on_the_base_commit_too_is_reported_and_blocks_only_when_the_profile_says(bool blocking, string status)
    {
        _plan = BugfixPlan;
        await PushAsync("fixed.txt", "already there");
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(proofBlocking: blocking), extraFile: "tests/cases.txt", extraContent: "Bug");

        Assert.Equal(blocking ? AcceptanceRunResult.Failed : AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var proof = json.RootElement.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "regression");
        Assert.Equal(status, proof.GetProperty("status").GetString());
        var finding = Assert.Single(proof.GetProperty("findings").EnumerateArray());
        Assert.Equal((BugfixProof.UnprovenRule, blocking), (finding.GetProperty("rule").GetString(), finding.GetProperty("blocking").GetBoolean()));
    }

    [Fact]
    public async Task A_task_that_is_not_a_bug_fix_has_no_proof()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync());

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        Assert.DoesNotContain(json.RootElement.GetProperty("gates").EnumerateArray(), g => g.GetProperty("kind").GetString() == "regression");
    }

    [Fact]
    public async Task Broken_build_is_a_failed_acceptance_with_the_build_output()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(build: "echo 'error CS1002: ; expected'; exit 3"));

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        using var json = JsonDocument.Parse(Assert.Single(await _reports.ListAsync(id, Ct)).ReportJson);
        var preparation = json.RootElement.GetProperty("preparation");
        Assert.Equal("build_failed", preparation.GetProperty("status").GetString());
        Assert.Contains("CS1002", preparation.GetProperty("build")[0].GetProperty("output").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_the_last_fix_fails_the_task_goes_to_a_human()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(maxFixes: 1), failing: "Export");

        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());
        await RunAgentsUntilAcceptanceAsync(id);
        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal(FactoryTaskStatus.WaitingHuman, task.Status);
        Assert.Equal(StopCode.FixesExhausted, task.StopCode);
        Assert.Equal([0, 1], (await _reports.ListAsync(id, Ct)).Select(r => r.Iteration));
    }

    [Fact]
    public async Task Fix_runs_only_the_failed_integration_tests_and_all_of_them_once_it_passes()
    {
        var log = Path.Combine(_root, "integration.log");
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(integrationLog: log), failingIntegration: "IntA");
        Assert.Equal(AcceptanceRunResult.Failed, await RunAcceptanceAsync());

        // The fix: the agent repairs what made T.IntA fail.
        var workspace = await _steps.EnsureAsync(id, Ct);
        File.Delete(Path.Combine(workspace.Path, "failing-int.txt"));
        await _workspaces.CommitAsync(workspace, "factory: fix 1", Ct);
        await RunAgentsUntilAcceptanceAsync(id);

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        // Baseline, first acceptance and its retry, then the fix's filtered run and the full run before release.
        var runs = await File.ReadAllLinesAsync(log, Ct);
        Assert.Equal(["[]", "[]", "[FullyQualifiedName=T.IntA]", "[FullyQualifiedName=T.IntA]", "[]"], runs);
        Assert.Equal([false, true], (await _reports.ListAsync(id, Ct)).Select(r => r.Passed));
    }

    [Fact]
    public async Task Without_publish_pr_a_passed_acceptance_leaves_the_push_to_the_security_review()
    {
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(publish: false));

        Assert.Equal(AcceptanceRunResult.Passed, await RunAcceptanceAsync());

        // The security review is the last check of the change: it pushes the branch once it passes (AgentRunner).
        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal(FactoryTaskStatus.Running, task.Status);
        Assert.Equal(StepKind.SecurityReview, (await _actions.ListStepRunsAsync(id, Ct))[^1].Step.Kind);
        var pushed = await _git.TryRunAsync(_root, ["--git-dir", _origin, "rev-parse", "--verify", "--quiet", $"refs/heads/{task.Branch}"], Ct);
        Assert.NotEqual(0, pushed.ExitCode);
    }

    [Fact]
    public async Task Acceptance_that_cannot_run_is_retried_not_sent_to_a_fix()
    {
        // Neither the profile nor the repository's stack names a build command.
        var id = await TaskAtAcceptanceAsync(await ProjectAsync(build: null));

        Assert.Equal(AcceptanceRunResult.Error, await RunAcceptanceAsync());

        var step = (await _actions.ListStepRunsAsync(id, Ct))[^1];
        Assert.Equal((StepKind.Acceptance, StepRunStatus.Queued), (step.Step.Kind, step.Status));
        Assert.Equal(0, (await _tasks.GetAsync(id, Ct))!.FixCount);
    }

    private async Task<AcceptanceRunResult> RunAcceptanceAsync()
    {
        var claim = await _broker.ClaimAsync("acceptance", [Executor.Tool], [StepKind.Acceptance], Ct);
        Assert.NotNull(claim);
        return await _runner.RunAsync(claim, "acceptance", Ct);
    }

    private async Task<long> ProjectAsync(string? build = "echo ok", int maxFixes = 3, string? integrationLog = null, bool publish = true, bool proofBlocking = false)
    {
        var proof = proofBlocking ? "\n  bugfix_proof: { blocking: true }" : "";
        var buildLine = build is null ? "" : $"  build: \"{build.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n";
        var integration = integrationLog is null
            ? "{ enabled: false }"
            : $"{{ command: \"pwsh -NoProfile -NonInteractive -File integration.ps1 -Results {{results}} -Log {integrationLog.Replace('\\', '/')}\" }}";
        var steps = publish ? "" : "steps:\n  publish: { enabled: false }\n";
        var yaml = $"""
            version: 1
            {steps}environment:
              restore: echo ok
            {buildLine}acceptance:
              max_fixes: {maxFixes}{proof}
              tests:
                unit: {"{"} command: "pwsh -NoProfile -NonInteractive -File unit.ps1 -Results {"{"}results{"}"}" {"}"}
                integration: {integration}
                lint: {"{"} enabled: false {"}"}
                coverage: {"{"} enabled: false {"}"}
                mutation: {"{"} enabled: false {"}"}
            """;
        var profile = ProfileLoader.FromYaml(yaml);
        Assert.True(profile.Document is not null, string.Join("; ", profile.Errors.Select(e => e.ToString())));
        return (await _projects.AddAsync(
            new NewProject($"orders-{Guid.NewGuid():N}"[..20], "#5e6ad2", Scm.GitHub, _origin, "main"), ProfileSource.Repo,
            profile.Document.ToJsonString(), cancellationToken: Ct)).Id;
    }

    /// <summary>
    /// A task of the project at its acceptance step, with the agents' work committed in its worktree: failing.txt
    /// names the tests that fail after the task. <paramref name="baseFailing"/> is what fails on the base commit.
    /// </summary>
    private async Task<long> TaskAtAcceptanceAsync(
        long projectId, string? failing = null, string? baseFailing = null, string? failingIntegration = null, bool deleteBaseFailing = false,
        string? extraFile = null, string extraContent = "on: push\n", bool fixedFile = false)
    {
        if (baseFailing is not null)
        {
            await PushAsync("failing.txt", baseFailing);
        }

        var (task, _) = await _tasks.AddAsync(new NewTask(projectId, TaskSource.Jira, $"REF-{Guid.NewGuid():N}", "Add order export", "d"), Ct);
        await _engine.AdmitAllAsync(Ct);
        var workspace = await _steps.EnsureAsync(task.Id, Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Export.cs"), "class Export {}", Ct);
        if (failing is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "failing.txt"), failing, Ct);
        }

        if (failingIntegration is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "failing-int.txt"), failingIntegration, Ct);
        }

        if (deleteBaseFailing)
        {
            File.Delete(Path.Combine(workspace.Path, "failing.txt"));
        }

        if (extraFile is not null)
        {
            var path = Path.Combine(workspace.Path, extraFile.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, extraContent, Ct);
        }

        if (fixedFile)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "fixed.txt"), "fixed", Ct);
        }



        await _workspaces.CommitAsync(workspace, "factory: implement", Ct);
        await RunAgentsUntilAcceptanceAsync(task.Id);
        return task.Id;
    }

    /// <summary>Completes the agent steps before the next acceptance with success verdicts (the agents are not under test).</summary>
    private async Task RunAgentsUntilAcceptanceAsync(long taskId)
    {
        while ((await _actions.ListStepRunsAsync(taskId, Ct))[^1].Step.Kind != StepKind.Acceptance)
        {
            var claim = await _broker.ClaimAsync("agents", Agents, Ct);
            Assert.NotNull(claim);
            Assert.True(await _broker.CompleteAsync(claim, "agents", RouteSimulator.Success(claim.Step), claim.Step == StepRef.Planning ? _plan : null, cancellationToken: Ct));
        }
    }

    private async Task<string> CreateOriginAsync()
    {
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(_root);
        await _git.RunAsync(_root, ["init", "--bare", "--quiet", "--initial-branch=main", origin], Ct);
        await _git.RunAsync(_root, ["init", "--quiet", "--initial-branch=main", seed], Ct);
        await File.WriteAllTextAsync(Path.Combine(seed, "unit.ps1"), UnitScript, Ct);
        await File.WriteAllTextAsync(Path.Combine(seed, "integration.ps1"), IntegrationScript, Ct);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "# orders-api\n", Ct);
        await _git.RunAsync(seed, ["add", "--all"], Ct);
        await _git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init"], Ct);
        await _git.RunAsync(seed, ["push", "--quiet", origin, "main"], Ct);
        return origin;
    }

    private async Task PushAsync(string file, string content)
    {
        var seed = Path.Combine(_root, "seed");
        await File.WriteAllTextAsync(Path.Combine(seed, file), content, Ct);
        await _git.RunAsync(seed, ["add", "--all"], Ct);
        await _git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "change"], Ct);
        await _git.RunAsync(seed, ["push", "--quiet", _origin, "main"], Ct);
    }
}

/// <summary>The security gates without containers: what a test sets, or a passed SAST gate.</summary>
internal sealed class FakeScanners : ISecurityScanners
{
    public IReadOnlyList<GateResult>? Results { get; set; }

    public string? Error { get; set; }

    public Task<IReadOnlyList<GateResult>> RunAsync(TaskWorkspace workspace, string baseCommit, SecurityGates settings, CancellationToken cancellationToken = default) =>
        Error is { } error
            ? throw new ScannerException(error)
            : Task.FromResult(Results ?? [new GateResult(GateKind.Sast, GateStatus.Passed, null, TimeSpan.Zero, "0 on changed lines.", [], [], [], [])]);
}
