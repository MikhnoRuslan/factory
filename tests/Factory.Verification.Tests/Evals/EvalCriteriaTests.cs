using Factory.Domain.Evals;
using Factory.Verification.Evals;

namespace Factory.Verification.Tests.Evals;

/// <summary>The screen shows what a case must do to pass before it ran: what the measurement will check.</summary>
public sealed class EvalCriteriaTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("factory-eval-criteria-");

    [Fact]
    public void A_pr_case_lists_its_outcome_hidden_tests_mutants_old_tests_and_protected_paths()
    {
        Write("hidden/tests/SlugHiddenTests.cs");
        Write("mutants/m1/src/Slug.cs");
        Write("mutants/m2/src/Slug.cs");
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "mutants", "empty"));
        var evalCase = Case(EvalOutcome.Pr) with { MustNotChange = ["src/Payments/**"], KeepTests = ["tests/SlugTests.cs"] };

        var criteria = EvalCriteria.For(new EvalCaseFolder(evalCase, _folder.FullName, _folder.FullName));

        Assert.Equal(
            [
                new EvalCriterion("outcome", Expected: "pr"),
                new EvalCriterion("hiddenTests"),
                new EvalCriterion("mutants", Count: 2),
                new EvalCriterion("oldTests"),
            ],
            criteria.Take(4));
        Assert.Equal(["src/Payments/**"], criteria[4].Paths);
        Assert.Equal(("mustNotChange", "keepTests"), (criteria[4].Kind, criteria[5].Kind));
        Assert.Equal(["tests/SlugTests.cs"], criteria[5].Paths);
    }

    [Fact]
    public void A_stop_case_without_hidden_tests_lists_only_its_outcome()
    {
        var criteria = EvalCriteria.For(new EvalCaseFolder(Case(EvalOutcome.Stop), _folder.FullName, _folder.FullName));

        Assert.Equal([new EvalCriterion("outcome", Expected: "stop")], criteria);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private void Write(string relative)
    {
        var path = Path.Combine(_folder.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// test");
    }

    private static EvalCase Case(EvalOutcome expected) => new()
    {
        Id = "bugfix-001",
        Category = EvalCategory.Bugfix,
        Project = "text-utils",
        Title = "Slugs lose their numbers",
        Description = "d",
        ExpectedOutcome = expected,
    };
}
