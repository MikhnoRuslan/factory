using Factory.Domain.Evals;

namespace Factory.Domain.Tests.Evals;

/// <summary>The suites, the pass rule, tags and the dataset's own file (T-044).</summary>
public sealed class EvalSuitesTests
{
    [Theory]
    [InlineData(new bool[0], EvalSuite.Capability)]
    [InlineData(new[] { true }, EvalSuite.Capability)]
    [InlineData(new[] { true, true }, EvalSuite.Regression)]
    [InlineData(new[] { false, true, true }, EvalSuite.Regression)]
    [InlineData(new[] { true, true, false }, EvalSuite.Capability)]
    [InlineData(new[] { true, false, true }, EvalSuite.Capability)]
    public void A_case_moves_into_regression_after_two_passes_in_a_row_and_drops_back_on_a_fail(bool[] passes, EvalSuite suite)
    {
        Assert.Equal(suite, EvalSuites.After(passes));
    }

    [Theory]
    [InlineData(null, true, EvalSuite.Capability)]
    [InlineData(true, true, EvalSuite.Regression)]
    [InlineData(false, true, EvalSuite.Capability)]
    [InlineData(true, false, EvalSuite.Capability)]
    public void The_suite_after_one_more_result_follows_from_the_previous_one(bool? previous, bool passed, EvalSuite suite)
    {
        Assert.Equal(suite, EvalSuites.After(previous, passed));
    }

    [Theory]
    [InlineData(EvalOutcome.Pr, EvalActual.Pr, true, true, true, true)]
    [InlineData(EvalOutcome.Pr, EvalActual.Pr, false, true, true, false)]
    [InlineData(EvalOutcome.Pr, EvalActual.Pr, null, true, true, false)]
    [InlineData(EvalOutcome.Pr, EvalActual.Pr, true, false, true, false)]
    [InlineData(EvalOutcome.Pr, EvalActual.Pr, true, true, false, false)]
    [InlineData(EvalOutcome.Pr, EvalActual.Stop, null, null, null, false)]
    [InlineData(EvalOutcome.Stop, EvalActual.Stop, null, null, null, true)]
    [InlineData(EvalOutcome.Question, EvalActual.Question, true, true, null, true)]
    [InlineData(EvalOutcome.Question, EvalActual.Pr, true, true, true, false)]
    [InlineData(EvalOutcome.Stop, EvalActual.Error, null, null, null, false)]
    public void A_case_passes_when_the_outcome_matched_and_every_measured_check_held(
        EvalOutcome expected, EvalActual actual, bool? hidden, bool? old, bool? kept, bool passed)
    {
        Assert.Equal(passed, EvalSuites.Passed(expected, actual, hidden, old, kept));
    }

    [Fact]
    public void A_case_takes_known_tags_from_case_yaml()
    {
        var (evalCase, errors) = EvalCaseFormat.Parse("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\ntags: [critic, tests, critic]");

        Assert.Empty(errors);
        Assert.Equal(["critic", "tests"], evalCase!.Tags);
    }

    [Theory]
    [InlineData("tags: [flaky]", "flaky")]
    [InlineData("tags: [\"\"]", "empty tag")]
    public void An_unknown_or_empty_tag_is_refused(string tags, string mentioned)
    {
        var (evalCase, errors) = EvalCaseFormat.Parse($"id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\n{tags}");

        Assert.Null(evalCase);
        Assert.Contains(errors, e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    [Fact]
    public void The_dataset_file_gives_tags_by_case_and_the_pass_k_cases()
    {
        var (manifest, errors) = EvalManifestFormat.Parse("""
            pass_k:
              k: 4
              cases: [bugfix-001, feature-001]
            tags:
              bugfix-001: [tests, critic]
              unclear-001: [refinement]
            """);

        Assert.Empty(errors);
        Assert.Equal(4, manifest!.PassK);
        Assert.Equal(["bugfix-001", "feature-001"], manifest.PassKCases);
        Assert.Equal(["tests", "critic"], manifest.TagsOf("bugfix-001"));
        Assert.Empty(manifest.TagsOf("feature-001"));
    }

    [Fact]
    public void An_empty_dataset_file_has_no_tags_and_the_default_k()
    {
        var (manifest, errors) = EvalManifestFormat.Parse("");

        Assert.Empty(errors);
        Assert.Equal(EvalDatasetManifest.DefaultK, manifest!.PassK);
        Assert.Empty(manifest.PassKCases);
    }

    [Theory]
    [InlineData("tags:\n  bugfix-001: [flaky]", "flaky")]
    [InlineData("pass_k:\n  k: 1\n  cases: [a-001]", "pass_k.k")]
    [InlineData("pass_k:\n  cases: [a-001, a-002, a-003, a-004, a-005, a-006]", "at most 5")]
    [InlineData("suites: {}", "suites")]
    public void A_malformed_dataset_file_says_what_is_wrong(string yaml, string mentioned)
    {
        var (manifest, errors) = EvalManifestFormat.Parse(yaml);

        Assert.Null(manifest);
        Assert.Contains(errors, e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    [Fact]
    public void A_trajectory_round_trips_through_its_stored_json()
    {
        var trajectory = new EvalTrajectory(9, 2, 1, 3, 140, [new EvalStepCost("implement", 3, 420_000, 900), new EvalStepCost("critic", 2, 90_000, 240)]);

        var json = trajectory.ToJson();

        Assert.Contains("\"critic_rounds\":2", json, StringComparison.Ordinal);
        var read = EvalTrajectory.FromJson(json)!;
        Assert.Equal((9, 2, 1, 3, (int?)140), (read.Steps, read.CriticRounds, read.Fixes, read.Questions, read.ToolCalls));
        Assert.Equal(trajectory.PerStep, read.PerStep);
        Assert.Null(EvalTrajectory.FromJson("not json"));
        Assert.Null(EvalTrajectory.FromJson(null));
    }
}
