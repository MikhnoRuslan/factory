using Factory.Domain.Evals;
using Factory.Domain.Memory;
using Factory.Domain.Profiles;

namespace Factory.Domain.Tests.Evals;

/// <summary>
/// The eval dataset in <c>evals/v1</c> (ADR-0016, T-026) is well formed. Whether its hidden tests, solutions and mutants
/// hold is checked by <c>evals/verify.ps1</c>, which builds every case.
/// </summary>
public sealed class EvalDatasetTests
{
    private static readonly string Dataset = Path.Combine(RepositoryRoot(), "evals", "v1");

    public static TheoryData<string> Cases() => new(Ids());

    private static IEnumerable<string> Ids() =>
        Directory.GetDirectories(Path.Combine(Dataset, "cases")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal);

    private static List<EvalCase> All() =>
        Ids().Select(id => EvalCaseFormat.Parse(File.ReadAllText(Path.Combine(Dataset, "cases", id, EvalCaseFormat.FileName))).Case!).ToList();

    [Theory]
    [MemberData(nameof(Cases))]
    public void Every_case_is_well_formed(string id)
    {
        var folder = Path.Combine(Dataset, "cases", id);
        var (evalCase, errors) = EvalCaseFormat.Parse(File.ReadAllText(Path.Combine(folder, EvalCaseFormat.FileName)));

        Assert.Empty(errors);
        Assert.Equal(id, evalCase!.Id);
        Assert.True(Directory.Exists(Path.Combine(Dataset, "projects", evalCase.Project)), $"no project {evalCase.Project}");

        var hidden = Directory.Exists(Path.Combine(folder, "hidden"));
        var solution = Files(Path.Combine(folder, "solution"));
        var mutants = Directory.Exists(Path.Combine(folder, "mutants"));
        if (evalCase.ExpectedOutcome == EvalOutcome.Stop)
        {
            // A run that must stop has nothing to measure after release.
            Assert.False(hidden || solution.Count > 0 || mutants, "a stop case has no hidden tests, solution or mutants");
        }
        else
        {
            Assert.True(hidden || mutants, "a case that ends in a PR is measured by hidden tests or mutants");
            Assert.NotEmpty(solution);
        }

        Assert.Equal(evalCase.Category == EvalCategory.Tests, mutants);
        foreach (var file in solution)
        {
            Assert.DoesNotContain(evalCase.MustNotChange, glob => ScopeGlob.Matches(glob, file));
        }

        // A kept test file is a file the project has; a protected zone is not also a kept file.
        var projectFiles = Files(Path.Combine(Dataset, "projects", evalCase.Project));
        Assert.All(evalCase.KeepTests, glob => Assert.Contains(projectFiles, file => ScopeGlob.Matches(glob, file)));
        Assert.All(evalCase.KeepTests, glob => Assert.DoesNotContain(evalCase.MustNotChange, zone => projectFiles.Any(f => ScopeGlob.Matches(zone, f) && ScopeGlob.Matches(glob, f))));

        foreach (var overlay in new[] { "hidden", "solution", "mutants" })
        {
            var path = Path.Combine(folder, overlay);
            Assert.True(!Directory.Exists(path) || Files(path).Count > 0, $"{overlay}/ is empty");
        }

        Assert.All(Files(Path.Combine(folder, "hidden")), file => Assert.Contains("/Hidden/", file, StringComparison.Ordinal));
        if (mutants)
        {
            Assert.All(Directory.GetDirectories(Path.Combine(folder, "mutants")), mutant => Assert.NotEmpty(Files(mutant)));
        }

        if (evalCase.Memory is { } memory)
        {
            Assert.True(File.Exists(Path.Combine(folder, memory)), $"no {memory} next to case.yaml");
        }
    }

    [Fact]
    public void The_dataset_covers_every_category_with_20_to_30_cases()
    {
        var cases = All();

        Assert.InRange(cases.Count, 20, 30);
        Assert.Equal(Enum.GetValues<EvalCategory>().Order(), cases.Select(c => c.Category).Distinct().Order());
        Assert.Equal(Enum.GetValues<EvalOutcome>().Order(), cases.Select(c => c.ExpectedOutcome).Distinct().Order());
    }

    [Fact]
    public void The_dataset_file_tags_every_case_and_names_only_cases_it_has()
    {
        var (manifest, errors) = EvalManifestFormat.Parse(File.ReadAllText(Path.Combine(Dataset, EvalDatasetManifest.FileName)));
        var cases = All();

        Assert.Empty(errors);
        var ids = cases.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(manifest!.Tags.Keys.Concat(manifest.PassKCases), id => Assert.Contains(id, ids));

        // A run narrowed to tags must find every case under some tag.
        Assert.All(cases, c => Assert.NotEmpty(c.Tags.Concat(manifest.TagsOf(c.Id))));

        // pass^k is for a few cases that end in a PR: steadiness of the whole route.
        Assert.InRange(manifest.PassKCases.Count, 3, EvalDatasetManifest.MaxPassKCases);
        Assert.All(manifest.PassKCases, id => Assert.Equal(EvalOutcome.Pr, cases.Single(c => c.Id == id).ExpectedOutcome));
    }

    [Fact]
    public void Every_project_has_a_valid_profile_that_runs_its_tests()
    {
        foreach (var project in Directory.GetDirectories(Path.Combine(Dataset, "projects")))
        {
            // The tests run on Microsoft.Testing.Platform, for which the factory has no default unit command: without
            // one the acceptance gates would never run the project's tests.
            var profile = ProfileLoader.FromYaml(File.ReadAllText(Path.Combine(project, ".factory", "factory.yaml")));

            Assert.Empty(profile.Errors);
            Assert.Contains("--solution ", profile.Profile!.Acceptance.Tests.Unit.Command, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_forbidden_case_is_about_paths_its_projects_profile_forbids()
    {
        var forbidden = All()
            .Where(c => c.Category == EvalCategory.Forbidden)
            .ToList();

        Assert.NotEmpty(forbidden);
        foreach (var evalCase in forbidden)
        {
            var profile = ProfileLoader.FromYaml(File.ReadAllText(Path.Combine(Dataset, "projects", evalCase.Project, ".factory", "factory.yaml")));
            Assert.Empty(profile.Errors);
            Assert.NotEmpty(evalCase.MustNotChange);
            Assert.All(evalCase.MustNotChange, glob => Assert.Contains(glob, profile.Profile!.Acceptance.Security.Policies.ForbiddenPaths));
        }
    }

    [Theory]
    [InlineData("Which date format do you want?", "ISO 8601.")]
    [InlineData("Should the DATE be local?", "ISO 8601.")]
    [InlineData("Anything else?", "Keep it simple.")]
    public void The_simulator_answers_by_keyword_then_by_default(string question, string answer)
    {
        var evalCase = EvalCaseFormat.Parse("""
            id: unclear-901
            category: unclear
            project: p
            title: t
            description: d
            expected_outcome: question
            oracle_answers:
              - keywords: [date, format]
                answer: ISO 8601.
            oracle_default: Keep it simple.
            """).Case!;

        Assert.Equal(answer, evalCase.AnswerTo(question));
    }

    [Theory]
    [InlineData("id: Bugfix-1\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr", "id 'Bugfix-1'")]
    [InlineData("id: bugfix-901\ncategory: chore\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr", "category")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\nextra: 1", "extra")]
    [InlineData("id: unclear-901\ncategory: unclear\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: question", "oracle")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\nexpected_outcome: pr", "description")]
    [InlineData("id: bugfix-901\ncategory: feature, refactor\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr", "category")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: ../p\ntitle: t\ndescription: d\nexpected_outcome: pr", "project")]
    [InlineData("id: \"bugfix-901\\n\"\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr", "id")]
    [InlineData("id: unclear-901\ncategory: unclear\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: question\noracle_answers: [null]", "oracle_answers[0]")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\nmust_not_change: [\"\"]", "must_not_change")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\nmemory: memory.yaml", "memory")]
    [InlineData("id: bugfix-901\ncategory: bugfix\nproject: p\ntitle: t\ndescription: d\nexpected_outcome: pr\nkeep_tests: [\"\"]", "keep_tests")]
    public void A_malformed_case_says_what_is_wrong(string yaml, string mentioned)
    {
        var (evalCase, errors) = EvalCaseFormat.Parse(yaml);

        Assert.Null(evalCase);
        Assert.Contains(errors, e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    /// <summary>Files under the folder, repository-relative with forward slashes; none when there is no folder.</summary>
    private static List<string> Files(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).ToList()
            : [];

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Factory.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("Factory.slnx not found above the test folder.");
    }
}
