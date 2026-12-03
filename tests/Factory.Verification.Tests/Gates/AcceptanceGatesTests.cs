using Factory.Domain.Profiles;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>
/// The test gates on a real repository with scripted test tools (ADR-0011): new failures block, failures of the base
/// commit and flaky tests do not, fix iterations run only what failed, coverage and mutations count changed lines only.
/// </summary>
public sealed class AcceptanceGatesTests : IAsyncLifetime
{
    private GateRepo _repo = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _repo = await GateRepo.CreateAsync();

    public async ValueTask DisposeAsync() => await _repo.DisposeAsync();

    [Fact]
    public async Task New_failure_blocks_and_one_failing_on_the_base_commit_does_not()
    {
        var unit = Gates(unit: GateRepo.Tool("gate", "-Failed Legacy,Export -Passed Ok"));
        var baseline = new Baseline(_repo.BaseCommit, new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Legacy"] });

        var result = await RunAsync(unit, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit, baseline), GateKind.Unit);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal(["T.Export"], result.NewFailures);
        Assert.Equal(["T.Legacy"], result.KnownFailures);
        Assert.Equal("1 new failures of 3 tests", result.Summary);

        var onlyLegacy = await RunAsync(Gates(unit: GateRepo.Tool("gate", "-Failed Legacy -Passed Ok")), new GateRun(GatePurpose.Acceptance, _repo.BaseCommit, baseline), GateKind.Unit);
        Assert.Equal((GateStatus.Passed, "2 tests, 1 failing on the base commit too"), (onlyLegacy.Status, onlyLegacy.Summary));
    }

    [Fact]
    public async Task Failed_test_is_retried_once_with_a_filter_and_a_pass_on_retry_is_flaky()
    {
        var result = await RunAsync(Gates(unit: GateRepo.Tool("flaky")), new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Unit);

        Assert.Equal(GateStatus.Passed, result.Status);
        Assert.Equal(["T.Flaky"], result.Flaky);
        Assert.Equal("FullyQualifiedName=T.Flaky", (await File.ReadAllTextAsync(Path.Combine(_repo.Path, "tools", "flaky.filter"), Ct)).Trim());
    }

    [Fact]
    public async Task Test_failing_again_on_retry_blocks()
    {
        var count = Path.Combine(_repo.Root, "runs.txt");

        var result = await RunAsync(Gates(unit: GateRepo.Tool("gate", $"-Failed Export -Count {count}")), new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Unit);

        Assert.Equal((GateStatus.Failed, 2), (result.Status, File.ReadAllLines(count).Length));
        Assert.Empty(result.Flaky);
    }

    [Fact]
    public async Task Test_missing_from_the_retry_still_fails()
    {
        // The retry's filter matched nothing of T.Export: it did not pass, so it is not flaky.
        var result = await RunAsync(Gates(unit: GateRepo.Tool("gate", "-Failed Export -Passed Ok -RetryPassed Ok")), new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Unit);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal(["T.Export"], result.NewFailures);
        Assert.Empty(result.Flaky);
    }

    [Fact]
    public async Task Fix_iteration_after_a_run_that_reported_no_tests_runs_them_all()
    {
        var record = Path.Combine(_repo.Root, "filter.txt");
        var settings = Gates() with { Integration = new IntegrationGateSettings { Command = GateRepo.Tool("gate", $"-Passed Orders -Record {record}") } };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Fix, _repo.BaseCommit, FailedIntegration: [AcceptanceGates.TimedOut]), GateKind.Integration);

        Assert.Equal(GateStatus.Passed, result.Status);
        Assert.Equal("", (await File.ReadAllTextAsync(record, Ct)).Trim());
    }

    [Fact]
    public async Task Coverage_command_of_the_profile_that_writes_no_report_fails()
    {
        var settings = Gates() with { Coverage = new CoverageGateSettings { Command = GateRepo.Tool("gate", "-Exit 0"), MinNewLines = 80 } };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Coverage);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Contains("cobertura", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Values_are_quoted_for_the_shell_so_nothing_in_them_expands()
    {
        Assert.Equal("'C:\\Factory $build\\it''s'", Environment("pwsh").Quote("C:\\Factory $build\\it's"));
        Assert.Equal("'/srv/Factory $build/it'\\''s'", Environment("/bin/sh").Quote("/srv/Factory $build/it's"));
    }

    [Fact]
    public async Task Exit_code_of_the_failing_native_command_is_kept_in_pwsh()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The factory runs commands through pwsh on Windows.");

        var native = await _repo.Environment.RunAsync(_repo.Workspace, "pwsh -NoProfile -Command 'exit 7'", new Dictionary<string, string?>(), TimeSpan.FromMinutes(1), Ct);
        var handled = await _repo.Environment.RunAsync(_repo.Workspace, "try { pwsh -NoProfile -Command 'exit 7' } catch { }; throw 'boom'", new Dictionary<string, string?>(), TimeSpan.FromMinutes(1), Ct);

        Assert.Equal((7, 1), (native.ExitCode, handled.ExitCode));
    }

    [Fact]
    public async Task Fix_iteration_runs_only_the_integration_tests_that_failed_plus_the_fix_filter()
    {
        var record = Path.Combine(_repo.Root, "filter.txt");
        var integration = new IntegrationGateSettings { Command = GateRepo.Tool("gate", $"-Passed Orders -Record {record}"), FixFilter = "Category=Smoke" };
        var settings = Gates() with { Integration = integration };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Fix, _repo.BaseCommit, FailedIntegration: ["T.Orders(id: 1)", "T.Orders(id: 2)", "T.Pay=Card"]), GateKind.Integration);

        Assert.Equal(GateStatus.Passed, result.Status);
        Assert.Equal(@"FullyQualifiedName=T.Orders|FullyQualifiedName=T.Pay\=Card|(Category=Smoke)", (await File.ReadAllTextAsync(record, Ct)).Trim());

        var nothingFailed = await RunAsync(settings with { Integration = integration with { FixFilter = null } }, new GateRun(GatePurpose.Fix, _repo.BaseCommit, FailedIntegration: []), GateKind.Integration);
        Assert.Equal(GateStatus.Skipped, nothingFailed.Status);
    }

    [Fact]
    public async Task Command_without_results_is_judged_by_its_exit_code_and_a_lint_failing_on_the_base_too_passes()
    {
        var lint = Gates(lint: GateRepo.Tool("gate", "-Exit 2"));

        var failed = await RunAsync(lint, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Lint);
        var known = await RunAsync(lint, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit,
            new Baseline(_repo.BaseCommit, new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Lint] = [AcceptanceGates.ExitCodeFailure] })), GateKind.Lint);

        Assert.Equal((GateStatus.Failed, "Exit code 2"), (failed.Status, failed.Summary));
        Assert.Equal([AcceptanceGates.ExitCodeFailure], failed.NewFailures);
        Assert.Equal(GateStatus.Passed, known.Status);
    }

    [Fact]
    public async Task Turned_off_gates_are_skipped_and_gates_without_a_command_not_configured()
    {
        var settings = Gates() with { Property = new GateSettings { Enabled = false } };

        var results = await _repo.Gates.RunAsync(_repo.Workspace, await _repo.PreparedAsync(), settings, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), Ct);

        Assert.Equal(
            [(GateKind.Unit, GateStatus.NotConfigured), (GateKind.Integration, GateStatus.NotConfigured), (GateKind.Property, GateStatus.Skipped),
             (GateKind.Lint, GateStatus.NotConfigured), (GateKind.Coverage, GateStatus.NotConfigured), (GateKind.Mutation, GateStatus.NotConfigured)],
            results.Select(r => (r.Kind, r.Status)));
        Assert.Contains("acceptance.tests.unit.command", results[0].Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Baseline_run_has_only_the_test_gates_and_no_retry()
    {
        var count = Path.Combine(_repo.Root, "runs.txt");

        var results = await _repo.Gates.RunAsync(_repo.Workspace, await _repo.PreparedAsync(),
            Gates(unit: GateRepo.Tool("gate", $"-Failed Legacy -Count {count}")), new GateRun(GatePurpose.Baseline, _repo.BaseCommit), Ct);

        Assert.Equal([GateKind.Unit, GateKind.Integration, GateKind.Property, GateKind.Lint], results.Select(r => r.Kind));
        Assert.Single(File.ReadAllLines(count));
        Assert.Equal(["T.Legacy"], AcceptanceGates.Failures(results)[GateKind.Unit]);
    }

    [Theory]
    [InlineData(60, GateStatus.Passed)]
    [InlineData(80, GateStatus.Failed)]
    public async Task Coverage_counts_new_executable_lines_from_the_unit_tests_report(int minimum, GateStatus expected)
    {
        // Lines 6-9 are new; 7 and 8 are executable and hit, 9 is executable and missed: 2 of 3.
        var settings = Gates(unit: GateRepo.Tool("cover", "-Hit 1,7,8 -Missed 9")) with { Coverage = new CoverageGateSettings { MinNewLines = minimum } };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Coverage);

        Assert.Equal((expected, minimum), (result.Status, result.Threshold));
        Assert.Equal(66.7, Math.Round(result.Score!.Value, 1));
        Assert.Equal("2/3 new lines covered (66.7%, minimum " + minimum + "%)", result.Summary);
        Assert.Equal(["src/App/Service.cs"], result.Failed);
    }

    [Fact]
    public async Task Mutation_score_counts_mutants_on_changed_lines_and_lists_the_escaped_ones()
    {
        var settings = Gates() with { Mutation = new MutationGateSettings { Command = GateRepo.Tool("mutate", "-Killed 2,7 -Survived 3,8"), MinScore = 60 } };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Mutation);

        // Lines 2 and 3 are old code: only the mutants on 7 (killed) and 8 (survived) count.
        Assert.Equal((GateStatus.Failed, 50.0), (result.Status, result.Score));
        var escaped = Assert.Single(result.Escaped!);
        Assert.Equal(("src/App/Service.cs", 8, "Equality"), (escaped.Path, escaped.Line, escaped.Mutator));
        Assert.Equal(["src/App/Service.cs:8"], result.NewFailures);
    }

    [Fact]
    public async Task Mutation_command_that_writes_no_report_fails()
    {
        var settings = Gates() with { Mutation = new MutationGateSettings { Command = GateRepo.Tool("gate", "-Exit 0"), MinScore = 50 } };

        var result = await RunAsync(settings, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Mutation);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Contains("mutation-report.json", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Dotnet_solution_gets_tests_with_results_and_coverage_lint_and_stryker()
    {
        Write("Orders.slnx", "<Solution />");

        var defaults = AcceptanceGates.Defaults(_repo.Path);

        Assert.Equal("dotnet test Orders.slnx --no-build {filter} --logger trx --results-directory {results} --collect \"Code Coverage;Format=cobertura\"", defaults[GateKind.Unit]);
        Assert.Equal("dotnet format Orders.slnx --verify-no-changes --no-restore --include {changed}", defaults[GateKind.Lint]);
        Assert.Equal("dotnet stryker --solution Orders.slnx --since:{base} --reporter json --output {results}", defaults[GateKind.Mutation]);
        Assert.False(defaults.ContainsKey(GateKind.Integration));
    }

    [Fact]
    public void Dotnet_solution_with_integration_test_projects_leaves_them_to_the_integration_gate()
    {
        Write("Orders.slnx", "<Solution />");
        Directory.CreateDirectory(Path.Combine(_repo.Path, "tests", "Orders.IntegrationTests"));
        Write("tests/Orders.IntegrationTests/Orders.IntegrationTests.csproj", "<Project />");

        var defaults = AcceptanceGates.Defaults(_repo.Path);

        Assert.Equal(
            "dotnet test Orders.slnx --no-build {filter:FullyQualifiedName!~Orders.IntegrationTests.} --logger trx --results-directory {results} --collect \"Code Coverage;Format=cobertura\"",
            defaults[GateKind.Unit]);
        Assert.Equal("dotnet test Orders.slnx --no-build {filter:FullyQualifiedName~Orders.IntegrationTests.} --logger trx --results-directory {results}", defaults[GateKind.Integration]);

        // An integration gate that is off or has its own command does not run them: the unit gate keeps them.
        var kept = AcceptanceGates.Defaults(_repo.Path, splitIntegration: false);
        Assert.Contains(" {filter} ", kept[GateKind.Unit], StringComparison.Ordinal);
        Assert.False(kept.ContainsKey(GateKind.Integration));
        Assert.False(AcceptanceGates.SplitsIntegration(Gates() with { Integration = new IntegrationGateSettings { Command = "dotnet test Smoke.csproj" } }));
        Assert.False(AcceptanceGates.SplitsIntegration(Gates() with { Integration = new IntegrationGateSettings { Enabled = false } }));
        Assert.True(AcceptanceGates.SplitsIntegration(Gates()));
    }

    [Fact]
    public async Task A_filter_of_the_command_is_kept_and_narrowed_for_the_retry()
    {
        var record = Path.Combine(_repo.Root, "filter.txt");

        var result = await RunAsync(Gates(unit: GateRepo.Tool("gate", $"-Failed Export -Record {record}") + " {filter:Category!=Slow}"),
            new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Unit);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal("(Category!=Slow)&(FullyQualifiedName=T.Export)", (await File.ReadAllTextAsync(record, Ct)).Trim());
    }

    [Fact]
    public async Task A_gate_on_the_changed_files_gets_them_skips_the_baseline_and_sees_everything_in_the_readiness_check()
    {
        Write("tools/args.ps1", "Set-Content -Path (Join-Path $PSScriptRoot 'args.txt') -Value ($args -join '|')");
        var args = Path.Combine(_repo.Path, "tools", "args.txt");
        var lint = Gates(lint: "pwsh -NoProfile -NonInteractive -File tools/args.ps1 {changed}");

        var acceptance = await RunAsync(lint, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), GateKind.Lint);
        var changed = (await File.ReadAllTextAsync(args, Ct)).Trim();
        var readiness = await RunAsync(lint, new GateRun(GatePurpose.Readiness, _repo.BaseCommit), GateKind.Lint);
        var everything = (await File.ReadAllTextAsync(args, Ct)).Trim();
        var baseline = await RunAsync(lint, new GateRun(GatePurpose.Baseline, _repo.BaseCommit), GateKind.Lint);

        Assert.Equal((GateStatus.Passed, "src/App/Service.cs|tests/App.Tests/ExportTests.cs"), (acceptance.Status, changed));
        Assert.Equal((GateStatus.Passed, "**/*"), (readiness.Status, everything));
        Assert.Equal(GateStatus.Skipped, baseline.Status);
    }

    [Fact]
    public async Task Readiness_run_does_not_retry_and_does_not_run_the_mutation_command()
    {
        var count = Path.Combine(_repo.Root, "runs.txt");
        var mutation = new MutationGateSettings { Command = GateRepo.Tool("mutate", "-Killed 7"), MinScore = 50 };
        var settings = Gates(unit: GateRepo.Tool("gate", $"-Failed Legacy -Count {count}")) with { Mutation = mutation };

        var results = await _repo.Gates.RunAsync(_repo.Workspace, await _repo.PreparedAsync(), settings, new GateRun(GatePurpose.Readiness, _repo.BaseCommit), Ct);

        Assert.Single(File.ReadAllLines(count));
        Assert.Equal(GateStatus.Failed, results.Single(r => r.Kind == GateKind.Unit).Status);
        Assert.Equal(GateStatus.Skipped, results.Single(r => r.Kind == GateKind.Mutation).Status);
        Assert.Empty(Directory.EnumerateFiles(_repo.Path, "mutation-report.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void Repository_on_the_testing_platform_sets_its_own_test_command_and_stryker_runs_its_tests_there()
    {
        Write("Orders.slnx", "<Solution />");
        Write("global.json", """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");

        var defaults = AcceptanceGates.Defaults(_repo.Path);

        Assert.False(defaults.ContainsKey(GateKind.Unit));
        Assert.Equal("dotnet stryker --solution Orders.slnx --test-runner mtp --since:{base} --reporter json --output {results}", defaults[GateKind.Mutation]);
    }

    [Fact]
    public void Node_package_gets_its_test_and_lint_scripts()
    {
        Write("package.json", """{ "scripts": { "test": "vitest run", "lint": "oxlint" } }""");
        Write("pnpm-lock.yaml", "");

        var defaults = AcceptanceGates.Defaults(_repo.Path);

        Assert.Equal(("pnpm test", "pnpm run lint"), (defaults[GateKind.Unit], defaults[GateKind.Lint]));
        Assert.False(defaults.ContainsKey(GateKind.Mutation));
    }

    private async Task<GateResult> RunAsync(TestGates settings, GateRun run, GateKind kind)
    {
        var results = await _repo.Gates.RunAsync(_repo.Workspace, await _repo.PreparedAsync(), settings, run, Ct);
        return results.Single(r => r.Kind == kind);
    }

    /// <summary>Every gate on but without a command (so not configured), except the ones given.</summary>
    private static TestGates Gates(string? unit = null, string? lint = null) => new()
    {
        Build = new GateSettings(),
        Unit = new GateSettings { Command = unit },
        Integration = new IntegrationGateSettings(),
        Property = new GateSettings(),
        Mutation = new MutationGateSettings { MinScore = 50 },
        Coverage = new CoverageGateSettings { MinNewLines = 80 },
        Lint = new GateSettings { Command = lint },
    };

    private void Write(string path, string content) => File.WriteAllText(Path.Combine(_repo.Path, path), content);

    private AcceptanceEnvironment Environment(string shell) =>
        new(_repo.Options with { Shell = shell }, _repo.Services, Microsoft.Extensions.Logging.Abstractions.NullLogger<AcceptanceEnvironment>.Instance);
}
