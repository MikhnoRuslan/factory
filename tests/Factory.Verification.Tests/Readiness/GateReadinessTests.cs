using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Verification.Gates;
using Factory.Verification.Readiness;
using Factory.Workspace;

namespace Factory.Verification.Tests.Readiness;

/// <summary>How a gate's run on the base commit becomes an item of the readiness check (T-035).</summary>
public sealed class GateReadinessTests
{
    private static readonly string Checkout = Path.GetTempPath();

    private static GateResult Result(GateStatus status, params string[] failed) =>
        new(GateKind.Unit, status, "dotnet test", TimeSpan.FromSeconds(12), "summary", failed, [], [], [], Output: "output");

    [Fact]
    public void A_gate_that_is_off_is_not_checked()
    {
        var item = GateReadiness.Gate(GateKind.Unit, new GateSettings { Enabled = false }, "dotnet test", null, null, Checkout);

        Assert.Equal(ReadinessStatus.Off, item.Status);
        Assert.Equal("gate.unit", item.Key);
    }

    [Fact]
    public void A_gate_without_a_command_will_be_skipped()
    {
        var item = GateReadiness.Gate(GateKind.Lint, new GateSettings(), null, null, null, Checkout);

        Assert.Equal(ReadinessStatus.Warning, item.Status);
        Assert.Equal("no_command", item.Code);
    }

    [Fact]
    public void A_passing_gate_is_ok()
    {
        var item = GateReadiness.Gate(GateKind.Unit, new GateSettings(), "dotnet test", Result(GateStatus.Passed), null, Checkout);

        Assert.Equal(ReadinessStatus.Ok, item.Status);
        Assert.Equal("gate_passed", item.Code);
        Assert.Equal("dotnet test", item.Params!["command"]);
    }

    [Fact]
    public void A_command_that_fails_without_results_is_broken()
    {
        var item = GateReadiness.Gate(
            GateKind.Unit, new GateSettings(), "dotnet test", Result(GateStatus.Failed, AcceptanceGates.ExitCodeFailure), null, Checkout);

        Assert.Equal(ReadinessStatus.Failed, item.Status);
        Assert.Equal("gate_broken", item.Code);
        Assert.Equal("output", item.Output);
    }

    [Fact]
    public void Tests_failing_on_the_base_commit_only_warn()
    {
        var item = GateReadiness.Gate(GateKind.Unit, new GateSettings(), "dotnet test", Result(GateStatus.Failed, "A.B", "A.C"), null, Checkout);

        Assert.Equal(ReadinessStatus.Warning, item.Status);
        Assert.Equal("gate_fails_on_base", item.Code);
        Assert.Equal("2", item.Params!["count"]);
    }

    [Fact]
    public void A_linter_failing_on_the_base_commit_warns_and_a_whole_repository_one_gets_a_fix_for_the_changed_files()
    {
        var failed = new GateResult(GateKind.Lint, GateStatus.Failed, "x", TimeSpan.FromSeconds(3), "Exit code 2",
            [AcceptanceGates.ExitCodeFailure], [AcceptanceGates.ExitCodeFailure], [], [], Output: "Whitespace formatting", ExitCode: 2);

        var scoped = GateReadiness.Gate(GateKind.Lint, new GateSettings(), "dotnet format Orders.slnx --verify-no-changes --include {changed}", failed, null, Checkout);
        var whole = GateReadiness.Gate(GateKind.Lint, new GateSettings(), "dotnet format Orders.slnx --verify-no-changes", failed, null, Checkout);

        Assert.Equal((ReadinessStatus.Warning, "lint_fails_on_base", null), (scoped.Status, scoped.Code, scoped.Fix));
        Assert.Equal((ReadinessStatus.Warning, "lint_fails_on_base_whole"), (whole.Status, whole.Code));
        Assert.Equal(new ReadinessFix("acceptance.tests.lint.command", "dotnet format Orders.slnx --verify-no-changes --include {changed}"), whole.Fix);

        // Any other exit code is dotnet format's own error: the command is broken.
        var broken = GateReadiness.Gate(GateKind.Lint, new GateSettings(), "dotnet format Orders.slnx --typo", failed with { ExitCode = 1 }, null, Checkout);
        Assert.Equal((ReadinessStatus.Failed, "gate_broken"), (broken.Status, broken.Code));
    }

    [Fact]
    public void A_mutation_gate_is_not_run_on_the_base_commit()
    {
        var skipped = new GateResult(GateKind.Mutation, GateStatus.Skipped, "dotnet stryker", TimeSpan.FromSeconds(2), "Not run", [], [], [], []);

        var item = GateReadiness.Gate(GateKind.Mutation, new MutationGateSettings { MinScore = 50 }, "dotnet stryker", skipped, null, Checkout);

        Assert.Equal((ReadinessStatus.Ok, "mutation_not_run"), (item.Status, item.Code));
    }

    [Fact]
    public void The_check_lists_which_test_projects_the_integration_gate_runs()
    {
        var checkout = Directory.CreateTempSubdirectory("factory-readiness-tests-");
        try
        {
            foreach (var name in new[] { "Orders.Tests", "Orders.IntegrationTests" })
            {
                Directory.CreateDirectory(Path.Combine(checkout.FullName, name));
                File.WriteAllText(Path.Combine(checkout.FullName, name, name + ".csproj"), "<Project />");
            }

            var item = GateReadiness.TestProjectsItem(checkout.FullName);

            Assert.Equal(("tests.projects", "test_projects_split"), (item!.Key, item.Code));
            Assert.Equal(("Orders.Tests", "Orders.IntegrationTests"), (item.Params!["unit"], item.Params["integration"]));
        }
        finally
        {
            checkout.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_gate_not_run_because_the_build_failed_says_so()
    {
        var item = GateReadiness.Gate(GateKind.Unit, new GateSettings(), "dotnet test", null, "build failed", Checkout);

        Assert.Equal("not_run_build_failed", item.Code);
    }

    [Fact]
    public void A_project_on_the_factory_source_is_checked_against_its_stored_files()
    {
        var profile = ProfileLoader.FromYaml(
            "version: 1\nskills:\n  - { path: skills/retries, steps: [implement] }\n  - { path: skills/gone, steps: [implement] }\n"
            + "custom_steps:\n  - { name: docs, after: implement, kind: agent, model: sonnet-5.5, prompt: prompts/docs.md }\n").Profile!;
        var stored = new ProjectFileTree([
            ProjectFile.FromText(".factory/skills/retries/SKILL.md", "---\nname: retries\n---\n"),
            ProjectFile.FromText(".factory/prompts/docs.md", "Write docs."),
        ]);
        var project = new Project(1, "orders-api", "#5e6ad2", Scm.GitHub, "https://example.test/acme/orders-api.git", "main", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var context = new ReadinessContext(project, profile, Path.Combine(Checkout, Guid.NewGuid().ToString("N")), "abc", "readiness", stored);

        var items = GateReadiness.ProfileFiles(context).ToDictionary(i => i.Key, i => i.Code);

        Assert.Equal("file_found", items["skill:skills/retries"]);
        Assert.Equal("file_missing", items["skill:skills/gone"]);
        Assert.Equal("file_found", items["prompt:prompts/docs.md"]);
    }

    [Fact]
    public void Stored_scripts_without_a_shebang_need_no_interpreter()
    {
        var stored = new ProjectFileTree([ProjectFile.FromText(".factory/skills/retries/run.txt", "plain text", executable: true)]);

        Assert.Empty(GateReadiness.Interpreters(stored));
    }

    [Theory]
    [InlineData("#!/usr/bin/env bash", "bash")]
    [InlineData("#!/usr/bin/env -S pwsh -NoProfile", "pwsh")]
    [InlineData("#!/bin/sh", "sh")]
    [InlineData("echo hi", null)]
    public void A_shebang_names_its_interpreter(string line, string? expected) =>
        Assert.Equal(expected, Executables.Interpreter(line));
}
