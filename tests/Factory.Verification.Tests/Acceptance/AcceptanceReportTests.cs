using System.Text.Json;
using Factory.Verification.Acceptance;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Acceptance;

/// <summary>The verdict and the report of one acceptance run: JSON for the database and the fix, markdown for people.</summary>
public sealed class AcceptanceReportTests
{
    private const string Commit = "1111111111111111111111111111111111111111";
    private const string Base = "2222222222222222222222222222222222222222";

    private static readonly PreparedEnvironment Ready = new(PreparationStatus.Ready, [], [], null, null, new Dictionary<string, string?>());

    [Fact]
    public void Passes_when_no_gate_failed_and_gates_without_a_command_do_not_block()
    {
        var report = Report(Ready, Gate(GateKind.Unit, GateStatus.Passed), Gate(GateKind.Integration, GateStatus.NotConfigured), Gate(GateKind.Lint, GateStatus.Skipped));

        Assert.True(report.Passed);
        Assert.Equal("All gates passed.", report.Summary);
        Assert.Contains("| integration | not configured |", report.Markdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_gate_fails_and_its_new_failures_its_output_and_escaped_mutants_are_in_the_report()
    {
        var unit = Gate(GateKind.Unit, GateStatus.Failed) with { NewFailures = ["T.Export"], Failed = ["T.Export", "T.Legacy"], KnownFailures = ["T.Legacy"], Output = "boom" };
        var mutation = Gate(GateKind.Mutation, GateStatus.Failed) with
        {
            Score = 42.857,
            Threshold = 50,
            Escaped = [new SurvivedMutant("src/Export.cs", 8, "Survived", "Equality", "a != b")],
        };
        var report = Report(Ready, unit, mutation);

        Assert.False(report.Passed);
        Assert.Equal("Failed: unit, mutation.", report.Summary);
        using var json = JsonDocument.Parse(report.ToJson());
        var gates = json.RootElement.GetProperty("gates");
        Assert.Equal(("T.Export", "T.Legacy", "boom"), (gates[0].GetProperty("new_failures")[0].GetString(), gates[0].GetProperty("known_failures")[0].GetString(), gates[0].GetProperty("output").GetString()));
        Assert.Equal((42.86, 50, 8), (gates[1].GetProperty("score").GetDouble(), gates[1].GetProperty("threshold").GetInt32(), gates[1].GetProperty("escaped_mutants")[0].GetProperty("line").GetInt32()));
        Assert.Contains("- `T.Export`", report.Markdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Declared_test_removals_are_listed_with_their_reasons()
    {
        var baseline = new Baseline(Base, new Dictionary<GateKind, IReadOnlyList<string>>(), null,
            new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Ok", "T.Old"] }, new Dictionary<GateKind, IReadOnlyList<string>>());
        var unit = Gate(GateKind.Unit, GateStatus.Passed) with { Tests = ["T.Ok"], Skipped = [] };
        var integrity = TestIntegrity.Check(baseline, [unit], [], "", [new RemovedTest("T.Old", "Replaced by T.New.")]);

        var report = Report(Ready, unit, integrity);

        Assert.True(report.Passed);
        Assert.Contains("**Tests removed as declared**\n\n- `T.Old` removed as declared: Replaced by T.New.", report.Markdown(), StringComparison.Ordinal);
        using var json = JsonDocument.Parse(report.ToJson());
        var finding = json.RootElement.GetProperty("gates")[1].GetProperty("findings")[0];
        Assert.Equal(("removed_test", false), (finding.GetProperty("rule").GetString(), finding.GetProperty("blocking").GetBoolean()));
    }

    [Fact]
    public void Environment_that_is_not_ready_fails_with_the_failing_command()
    {
        var build = new CommandRun("dotnet build Orders.slnx --no-restore", 1, false, TimeSpan.FromSeconds(9), "error CS1002");
        var report = Report(new PreparedEnvironment(PreparationStatus.BuildFailed, [], [build], null, "Build failed: dotnet build Orders.slnx --no-restore", new Dictionary<string, string?>()));

        Assert.False(report.Passed);
        using var json = JsonDocument.Parse(report.ToJson());
        Assert.Equal("build_failed", json.RootElement.GetProperty("preparation").GetProperty("status").GetString());
        Assert.Equal("error CS1002", json.RootElement.GetProperty("preparation").GetProperty("build")[0].GetProperty("output").GetString());
        Assert.Contains("`dotnet build Orders.slnx --no-restore` exited with 1.", report.Markdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Long_lists_and_outputs_are_cut_and_the_total_is_kept()
    {
        var names = Enumerable.Range(1, 150).Select(i => $"T.Case{i}").ToList();
        var unit = Gate(GateKind.Unit, GateStatus.Failed) with { Failed = names, NewFailures = names, Output = new string('x', 10_000) };

        using var json = JsonDocument.Parse(Report(Ready, unit).ToJson());
        var gate = json.RootElement.GetProperty("gates")[0];

        Assert.Equal((AcceptanceReport.MaxListed, 150), (gate.GetProperty("failed").GetArrayLength(), gate.GetProperty("failed_total").GetInt32()));
        Assert.Equal(AcceptanceReport.MaxOutputChars + 1, gate.GetProperty("output").GetString()!.Length);
    }

    private static AcceptanceReport Report(PreparedEnvironment preparation, params GateResult[] gates) =>
        new(0, Commit, Base, preparation, new Baseline(Base, new Dictionary<GateKind, IReadOnlyList<string>>()), gates);

    private static GateResult Gate(GateKind kind, GateStatus status) =>
        new(kind, status, "cmd", TimeSpan.FromSeconds(1), $"{kind} {status}", [], [], [], []);
}
