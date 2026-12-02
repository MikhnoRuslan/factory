using Factory.Verification.Evals;
using Factory.Workspace;

namespace Factory.Verification.Tests.Evals;

/// <summary>
/// The harness on the real dataset: the cases load, and a released branch is measured as <c>evals/verify.ps1</c>
/// checks the reference solution. Measuring builds and tests the project several times, so it runs only with
/// <c>FACTORY_GATE_TESTS=1</c>.
/// </summary>
public sealed class EvalMeasurerTests : IDisposable
{
    private static readonly string Root = Path.Combine(RepositoryRoot(), "evals");

    private readonly string _work = Path.Combine(Path.GetTempPath(), "factory-eval-tests-" + Guid.NewGuid().ToString("N")[..8]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_dataset_loads_with_its_projects_and_overlays()
    {
        var cases = EvalDataset.Load(Root, "v1");

        Assert.Equal(26, cases.Count);
        var tests = cases.Single(c => c.Case.Id == "tests-001");
        Assert.Equal(4, tests.Mutants.Count);
        Assert.Null(tests.Hidden);
        Assert.NotNull(cases.Single(c => c.Case.Id == "bugfix-001").Hidden);
        Assert.All(cases, c => Assert.True(Directory.Exists(c.ProjectFolder)));
    }

    [Fact]
    public void A_missing_dataset_says_so()
    {
        Assert.Throws<EvalDatasetException>(() => EvalDataset.Load(null, "v1"));
        Assert.Throws<EvalDatasetException>(() => EvalDataset.Load(Root, "v999"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_with_the_solution_passes_the_hidden_tests_and_one_without_fails(bool solved)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") == "1", "Set FACTORY_GATE_TESTS=1 to measure a branch for real.");
        var evalCase = EvalDataset.Load(Root, "v1").Single(c => c.Case.Id == "bugfix-001");
        var (origin, baseCommit) = await OriginAsync(evalCase, solved);
        var options = new EvalOptions { WorkDirectory = _work };
        var work = Path.Combine(_work, "measure");
        Directory.CreateDirectory(work);

        var measured = await new EvalMeasurer(options).MeasureAsync(evalCase, origin, "factory/1", released: null, baseCommit, work, Ct);

        Assert.Equal(new BranchMeasurement(HiddenTestsPassed: solved, OldTestsPassed: true, MustNotChangeKept: true), measured with { Details = BranchDetails.None });
        Assert.Equal(solved, measured.Details.HiddenTestsOutput is null);
    }

    public void Dispose() => WorkspaceManager.DeleteDirectory(_work);

    /// <summary>A bare origin of the case's project with the branch <c>factory/1</c>: the solution on it, or a harmless change.</summary>
    private async Task<(string Origin, string BaseCommit)> OriginAsync(EvalCaseFolder evalCase, bool solved)
    {
        var git = new GitRunner();
        var seed = Path.Combine(_work, "seed");
        EvalMeasurer.CopyTree(evalCase.ProjectFolder, seed);
        await git.RunAsync(seed, ["init", "--quiet", "--initial-branch=main"], Ct);
        await git.RunAsync(seed, ["-c", "core.autocrlf=input", "-c", "core.safecrlf=false", "add", "--all"], Ct);
        await git.RunAsync(seed, ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "--quiet", "-m", "base"], Ct);
        var baseCommit = await git.RunAsync(seed, ["rev-parse", "HEAD"], Ct);
        await git.RunAsync(seed, ["checkout", "--quiet", "-b", "factory/1"], Ct);
        if (solved)
        {
            EvalMeasurer.CopyTree(Path.Combine(evalCase.Folder, "solution"), seed);
        }
        else
        {
            await File.AppendAllTextAsync(Path.Combine(seed, "README.md"), "\nTouched.\n", Ct);
        }

        await git.RunAsync(seed, ["-c", "core.autocrlf=input", "-c", "core.safecrlf=false", "add", "--all"], Ct);
        await git.RunAsync(seed, ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "--quiet", "-m", "task"], Ct);
        var origin = Path.Combine(_work, "origin.git");
        await git.RunAsync(_work, ["clone", "--quiet", "--bare", seed, origin], Ct);
        return (origin, baseCommit);
    }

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
