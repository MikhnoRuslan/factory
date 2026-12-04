using Factory.Data;
using Factory.Domain.Evals;
using Factory.Verification.Evals;

namespace Factory.Verification.Tests.Evals;

/// <summary>A run of a subset of the dataset (T-044): by suite, by tags, with pass^k for the few cases that have it.</summary>
public sealed class EvalSelectionTests
{
    private static readonly EvalCase[] Cases =
    [
        Case("bugfix-001", "tests", "critic"),
        Case("feature-001", "planning", "critic"),
        Case("unclear-001", "refinement"),
    ];

    private static readonly EvalDatasetManifest Manifest =
        new(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), 3, ["bugfix-001", "unclear-001"]);

    /// <summary>bugfix-001 passed twice in a row (regression); feature-001 passed, then failed; unclear-001 never ran.</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<EvalTrial>> History = new Dictionary<string, IReadOnlyList<EvalTrial>>(StringComparer.Ordinal)
    {
        ["bugfix-001"] = [Trial(true, EvalSuite.Capability), Trial(true, EvalSuite.Regression)],
        ["feature-001"] = [Trial(true, EvalSuite.Capability), Trial(false, EvalSuite.Capability)],
    };

    [Fact]
    public void Without_a_choice_a_run_takes_every_case_once()
    {
        var chosen = EvalSelection.Choose(Cases, History, Manifest, EvalRunRequest.All);

        Assert.Equal(["bugfix-001", "feature-001", "unclear-001"], chosen.Select(c => c.Case.Id));
        Assert.All(chosen, c => Assert.Equal(1, c.Trials));
    }

    [Fact]
    public void A_suite_takes_the_cases_its_history_puts_there()
    {
        Assert.Equal(["bugfix-001"], EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(EvalSuite.Regression)).Select(c => c.Case.Id));
        Assert.Equal(["feature-001", "unclear-001"], EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(EvalSuite.Capability)).Select(c => c.Case.Id));
    }

    [Fact]
    public void Tags_take_the_cases_with_any_of_them_and_combine_with_a_suite()
    {
        Assert.Equal(["bugfix-001", "feature-001"], EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(Tags: ["critic"])).Select(c => c.Case.Id));
        Assert.Equal(["feature-001", "unclear-001"], EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(Tags: ["planning", "refinement"])).Select(c => c.Case.Id));
        Assert.Equal(["bugfix-001"], EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(EvalSuite.Regression, ["critic"])).Select(c => c.Case.Id));
        Assert.Empty(EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(EvalSuite.Regression, ["refinement"])));
    }

    [Fact]
    public void Pass_k_gives_k_tries_to_the_manifests_cases_only()
    {
        var chosen = EvalSelection.Choose(Cases, History, Manifest, new EvalRunRequest(PassK: true));

        Assert.Equal([3, 1, 3], chosen.Select(c => c.Trials));
    }

    [Fact]
    public void A_case_never_run_is_capability()
    {
        Assert.Equal(EvalSuite.Capability, EvalSelection.SuiteOf("unclear-001", History));
        Assert.Equal(EvalSuite.Regression, EvalSelection.SuiteOf("bugfix-001", History));
    }

    private static EvalCase Case(string id, params string[] tags) => new()
    {
        Id = id,
        Category = EvalCategory.Bugfix,
        Project = "p",
        Title = "t",
        Description = "d",
        ExpectedOutcome = EvalOutcome.Pr,
        Tags = tags,
    };

    private static EvalTrial Trial(bool passed, EvalSuite after) =>
        new(1, 1, 1, passed ? EvalActual.Pr : EvalActual.Stop, passed, after, 0, 0, DateTimeOffset.UnixEpoch);
}
