using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>The proof of a bug fix (T-043): a test that passes with the change fails on the base commit.</summary>
public sealed class BugfixProofTests
{
    private static readonly Baseline Base = new("base", new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Legacy"] });

    private static readonly GateResult[] Head = [Unit(["T.Ok", "T.Rounds", "T.Legacy"], failed: ["T.Legacy"])];

    [Fact]
    public void A_test_that_fails_before_and_passes_after_proves_the_fix()
    {
        var result = Judge([Unit(["T.Ok", "T.Rounds", "T.Legacy"], failed: ["T.Rounds", "T.Legacy"])]);

        Assert.Equal((GateKind.Regression, GateStatus.Passed), (result.Kind, result.Status));
        Assert.Equal(["T.Rounds"], result.Tests);
        Assert.StartsWith("1 tests fail before the change and pass after it: T.Rounds", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, GateStatus.Passed)]
    [InlineData(true, GateStatus.Failed)]
    public void Tests_that_pass_on_the_base_commit_too_do_not_prove_it_and_block_only_when_asked(bool blocking, GateStatus status)
    {
        // T.Legacy fails on the base commit but failed there before the task too, and fails after it: no proof.
        var result = Judge([Unit(["T.Ok", "T.Rounds", "T.Legacy"], failed: ["T.Legacy"])], blocking: blocking);

        Assert.Equal(status, result.Status);
        var finding = Assert.Single(result.Findings!);
        Assert.Equal((BugfixProof.UnprovenRule, blocking), (finding.Rule, finding.Blocking));
        Assert.Equal(blocking ? 1 : 0, result.NewFailures.Count);
    }

    [Fact]
    public void No_changed_test_files_is_no_proof()
    {
        var result = BugfixProof.Judge(Head, null, Base, 0, null, blocking: true, TimeSpan.Zero);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Contains("no test files", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Tests_that_could_not_run_on_the_base_commit_are_inconclusive_and_never_block()
    {
        var result = BugfixProof.Judge(Head, null, Base, 2, "Build failed: dotnet build", blocking: true, TimeSpan.Zero);

        Assert.Equal(GateStatus.Skipped, result.Status);
        Assert.Equal(BugfixProof.InconclusiveRule, Assert.Single(result.Findings!).Rule);
        Assert.False(result.Findings![0].Blocking);
    }

    [Fact]
    public void A_gate_without_results_on_the_base_commit_makes_a_missing_proof_inconclusive()
    {
        GateResult[] head = [.. Head, Gate(GateKind.Integration, ["T.IntOk", "T.IntBug"], [])];
        GateResult[] onBase =
        [
            Unit(["T.Ok", "T.Rounds", "T.Legacy"], failed: ["T.Legacy"]),
            new(GateKind.Integration, GateStatus.Failed, "it", TimeSpan.Zero, "Exit code 1", [AcceptanceGates.ExitCodeFailure], [], [], []),
        ];

        var result = BugfixProof.Judge(head, onBase, Base, 1, null, blocking: true, TimeSpan.Zero);

        Assert.Equal(GateStatus.Skipped, result.Status);
        Assert.Contains("integration", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tests/Orders.Tests/TotalsTests.cs", true)]
    [InlineData("src/Orders.Tests/Totals.cs", true)]
    [InlineData("src/OrdersTests.cs", true)]
    [InlineData("web/src/totals.test.ts", true)]
    [InlineData("web/src/totals.spec.tsx", true)]
    [InlineData("pkg/test_totals.py", true)]
    [InlineData("pkg/totals_test.go", true)]
    [InlineData("src/Orders/Totals.cs", false)]
    [InlineData("src/Orders/Testing.cs", false)]
    [InlineData("web/src/latest.ts", false)]
    public void Test_files_are_found_by_folder_and_name(string path, bool test) =>
        Assert.Equal(test, BugfixProof.IsTestFile(path));

    private static GateResult Judge(IReadOnlyList<GateResult> onBase, bool blocking = false) =>
        BugfixProof.Judge(Head, onBase, Base, 1, null, blocking, TimeSpan.Zero);

    private static GateResult Unit(IReadOnlyList<string> ran, IReadOnlyList<string> failed) => Gate(GateKind.Unit, ran, failed);

    private static GateResult Gate(GateKind kind, IReadOnlyList<string> ran, IReadOnlyList<string> failed) =>
        new(kind, failed.Count > 0 ? GateStatus.Failed : GateStatus.Passed, "unit", TimeSpan.Zero, "", failed, failed, [], [], Tests: ran, Skipped: []);
}
