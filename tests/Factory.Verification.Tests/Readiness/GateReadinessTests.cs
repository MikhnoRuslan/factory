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
    public void A_gate_not_run_because_the_build_failed_says_so()
    {
        var item = GateReadiness.Gate(GateKind.Unit, new GateSettings(), "dotnet test", null, "build failed", Checkout);

        Assert.Equal("not_run_build_failed", item.Code);
    }

    [Theory]
    [InlineData("#!/usr/bin/env bash", "bash")]
    [InlineData("#!/usr/bin/env -S pwsh -NoProfile", "pwsh")]
    [InlineData("#!/bin/sh", "sh")]
    [InlineData("echo hi", null)]
    public void A_shebang_names_its_interpreter(string line, string? expected) =>
        Assert.Equal(expected, Executables.Interpreter(line));
}
