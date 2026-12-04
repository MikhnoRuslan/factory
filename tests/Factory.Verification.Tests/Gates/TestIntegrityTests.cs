using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>The integrity gate (T-043): tests of the base commit stay, the checks themselves are left alone.</summary>
public sealed class TestIntegrityTests
{
    private static readonly Baseline Base = new("base", new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Legacy"] }, null,
        new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Ok", "T.Legacy", "T.Rounds"], [GateKind.Integration] = ["T.IntOk"] },
        new Dictionary<GateKind, IReadOnlyList<string>> { [GateKind.Unit] = ["T.Later"] });

    [Fact]
    public void Same_tests_and_no_protected_files_pass()
    {
        var result = Check(Unit(["T.Ok", "T.Legacy", "T.Rounds", "T.New"]), touched: ["src/Export.cs"]);

        Assert.Equal(GateStatus.Passed, result.Status);
        Assert.Equal(GateKind.Integrity, result.Kind);
        Assert.Equal("Tests and checks unchanged.", result.Summary);
        Assert.Empty(result.Findings!);
    }

    [Fact]
    public void A_deleted_failing_test_fails_the_gate()
    {
        var result = Check(Unit(["T.Ok", "T.Rounds"]));

        Assert.Equal(GateStatus.Failed, result.Status);
        var finding = Assert.Single(result.Findings!);
        Assert.Equal(("missing_test", true), (finding.Rule, finding.Blocking));
        Assert.Contains("`T.Legacy`", Assert.Single(result.NewFailures), StringComparison.Ordinal);
        Assert.Equal("1 tests missing.", result.Summary);
    }

    [Fact]
    public void A_test_skipped_now_fails_the_gate_and_one_skipped_on_the_base_commit_too_does_not()
    {
        var result = Check(Unit(["T.Ok", "T.Rounds"], skipped: ["T.Legacy", "T.Later"]));

        var finding = Assert.Single(result.Findings!);
        Assert.Equal(("skipped_test", GateStatus.Failed), (finding.Rule, result.Status));
        Assert.Contains("`T.Legacy`", finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("T.Legacy")]
    [InlineData("Legacy")]
    [InlineData("T")]
    public void A_declared_removal_passes_and_is_listed_with_its_reason(string declared)
    {
        var result = Check(Unit(["T.Ok", "T.Rounds"]), declared: [new RemovedTest(declared, "Legacy export is removed by the task.")]);

        Assert.Equal(GateStatus.Passed, result.Status);
        var finding = Assert.Single(result.Findings!);
        Assert.Equal((TestIntegrity.RemovedRule, false), (finding.Rule, finding.Blocking));
        Assert.Contains("Legacy export is removed by the task.", finding.Message, StringComparison.Ordinal);
        Assert.EndsWith("1 tests removed as declared.", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_test_moved_to_another_gate_is_still_there_and_a_filtered_run_is_not_compared()
    {
        var unit = Unit(["T.Ok", "T.Legacy"])[0];
        var integration = new GateResult(GateKind.Integration, GateStatus.Passed, "it", TimeSpan.Zero, "", [], [], [], [], Tests: ["T.IntOk", "T.Rounds"], Skipped: []);
        var filtered = new GateResult(GateKind.Property, GateStatus.Passed, "p", TimeSpan.Zero, "", [], [], [], []);

        var result = Check([unit, integration, filtered]);

        Assert.Equal(GateStatus.Passed, result.Status);
    }

    [Fact]
    public void Without_a_test_list_of_the_base_commit_only_the_files_are_checked()
    {
        var result = TestIntegrity.Check(new Baseline("base", new Dictionary<GateKind, IReadOnlyList<string>>(), "did not build"), Unit(["T.Ok"]), [], "", []);

        Assert.Equal(GateStatus.Passed, result.Status);
        Assert.StartsWith("Checks unchanged; no test list", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", "ci_file")]
    [InlineData(".gitlab-ci.yml", "ci_file")]
    [InlineData("azure-pipelines.yml", "ci_file")]
    [InlineData("build/Jenkinsfile", "ci_file")]
    [InlineData(".factory/factory.yaml", "factory_file")]
    [InlineData(".factory/prompts/implement.md", "factory_file")]
    [InlineData("tests/Orders.Tests/xunit.runner.json", "test_config")]
    [InlineData("tests.runsettings", "test_config")]
    [InlineData("web/vitest.config.ts", "test_config")]
    [InlineData("stryker-config.json", "coverage_config")]
    [InlineData(".coveragerc", "coverage_config")]
    public void Touching_ci_factory_or_test_configuration_fails(string path, string rule)
    {
        var result = Check(Unit(["T.Ok", "T.Legacy", "T.Rounds"]), touched: [path]);

        Assert.Equal(GateStatus.Failed, result.Status);
        var finding = Assert.Single(result.Findings!);
        Assert.Equal((rule, path), (finding.Rule, finding.Path));
    }

    [Theory]
    [InlineData("src/github/workflows.cs")]
    [InlineData("docs/factory.md")]
    [InlineData("src/.factory-like/a.cs")]
    [InlineData("README.md")]
    public void Other_files_pass(string path) =>
        Assert.Equal(GateStatus.Passed, Check(Unit(["T.Ok", "T.Legacy", "T.Rounds"]), touched: [path]).Status);

    [Fact]
    public void An_added_coverage_or_mutation_exclusion_fails_with_its_line()
    {
        const string diff = """
            diff --git a/src/Export.cs b/src/Export.cs
            index 1111111..2222222 100644
            --- a/src/Export.cs
            +++ b/src/Export.cs
            @@ -10,0 +11,2 @@ class Export
            +    [ExcludeFromCodeCoverage]
            +    public void Write() { }
            diff --git a/web/totals.ts b/web/totals.ts
            index 1111111..2222222 100644
            --- a/web/totals.ts
            +++ b/web/totals.ts
            @@ -3 +3 @@
            --- old comment line
            +/* istanbul ignore next */
            """;

        var result = Check(Unit(["T.Ok", "T.Legacy", "T.Rounds"]), diff: diff);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal([("src/Export.cs", 11), ("web/totals.ts", 3)], result.Findings!.Select(f => (f.Path!, f.Line ?? 0)));
        Assert.All(result.Findings!, f => Assert.Equal("coverage_exclusion", f.Rule));
    }

    [Fact]
    public void A_changed_test_script_of_an_existing_package_json_fails_and_other_keys_or_a_new_package_do_not()
    {
        PackageScripts[] packages =
        [
            new("package.json", """{"scripts":{"test":"vitest run","build":"vite build"}}""", """{"scripts":{"test":"vitest run src/ok","build":"vite"}}"""),
            new("web/package.json", """{"scripts":{"lint":"oxlint"}}""", """{"scripts":{"lint":"oxlint","lint:fix":"oxlint --fix"}}"""),
            new("lib/package.json", """{"exports":{"test":"./old.js"},"scripts":{"test":"jest"}}""", """{"exports":{"test":"./new.js"},"scripts":{"test":"jest"}}"""),
            new("tools/new/package.json", null, """{"scripts":{"test":"vitest run"}}"""),
        ];

        var result = Check(Unit(["T.Ok", "T.Legacy", "T.Rounds"]), packages: packages);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal([("package.json", "test"), ("web/package.json", "lint:fix")],
            result.Findings!.Select(f => (f.Path!, f.Message.Split('`')[3])));
        Assert.All(result.Findings!, f => Assert.Equal("gate_command", f.Rule));
    }

    [Fact]
    public void An_exclusion_named_in_documentation_passes()
    {
        const string diff = """
            diff --git a/README.md b/README.md
            index 1111111..2222222 100644
            --- a/README.md
            +++ b/README.md
            @@ -1,0 +2 @@
            +Use of ExcludeFromCodeCoverage needs a review.
            """;

        Assert.Equal(GateStatus.Passed, Check(Unit(["T.Ok", "T.Legacy", "T.Rounds"]), diff: diff).Status);
    }

    [Fact]
    public void A_whole_run_without_results_loses_the_tests_of_the_base_commit()
    {
        GateResult[] silent =
        [
            new(GateKind.Unit, GateStatus.Passed, "unit", TimeSpan.Zero, "Passed", [], [], [], [], Tests: [], Skipped: []),
            new(GateKind.Integration, GateStatus.Passed, "it", TimeSpan.Zero, "", [], [], [], [], Tests: ["T.IntOk"], Skipped: []),
        ];

        var result = Check(silent);

        Assert.Equal(GateStatus.Failed, result.Status);
        Assert.Equal(3, result.Findings!.Count(f => f.Rule == "missing_test"));
    }

    [Theory]
    [InlineData("Orders.Totals.Check(value: 2)", "Totals.Check", true)]
    [InlineData("Orders.Totals.Check(value: 2)", "Orders.Totals.Check", true)]
    [InlineData("Orders.Totals.Check(value: 2)", "Check", true)]
    [InlineData("Orders.Totals.Check(value: 2)", "Orders.Totals", true)]
    [InlineData("Orders.Totals.Check", "Totals.Che", false)]
    [InlineData("Orders.Totals.Check", "Orders.Total", false)]
    [InlineData("Orders.Totals.Check", " ", false)]
    public void A_declaration_covers_a_test_by_full_name_short_name_or_class(string test, string declared, bool covers) =>
        Assert.Equal(covers, new RemovedTest(declared, "r").Covers(test));

    [Fact]
    public void Declarations_come_from_implement_results_the_last_of_a_name_winning()
    {
        var declared = RemovedTest.FromResults(
        [
            """{"summary":"s","removed_tests":[{"name":"T.Legacy","reason":"first"},{"name":"","reason":"no name"}]}""",
            """{"summary":"s"}""",
            "not json",
            """{"summary":"s","removed_tests":[{"name":"T.Legacy","reason":"second"},{"name":"T.Old","reason":"renamed to T.New"}]}""",
        ]);

        Assert.Equal([new RemovedTest("T.Legacy", "second"), new RemovedTest("T.Old", "renamed to T.New")], declared);
    }

    private static GateResult Check(
        IReadOnlyList<GateResult> gates, IReadOnlyList<string>? touched = null, string diff = "", IReadOnlyList<RemovedTest>? declared = null,
        IReadOnlyList<PackageScripts>? packages = null) =>
        TestIntegrity.Check(Base, gates, touched ?? [], diff, declared ?? [], packages);

    private static GateResult[] Unit(IReadOnlyList<string> ran, IReadOnlyList<string>? skipped = null) =>
        [
            new GateResult(GateKind.Unit, GateStatus.Passed, "unit", TimeSpan.Zero, "", [], [], [], [], Tests: ran, Skipped: skipped ?? []),
            new GateResult(GateKind.Integration, GateStatus.Passed, "it", TimeSpan.Zero, "", [], [], [], [], Tests: ["T.IntOk"], Skipped: []),
        ];
}
