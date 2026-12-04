using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Verification.Gates;
using Factory.Workspace;

namespace Factory.Verification.Tests.Gates;

/// <summary>The baseline on a base commit: computed on a clean worktree of it, cached per commit and settings.</summary>
public sealed class BaselinesTests : IAsyncLifetime
{
    private GateRepo _repo = null!;
    private string _origin = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _repo = await GateRepo.CreateAsync();

        // The project's remote: a bare clone of the repository with its two commits.
        _origin = Path.Combine(_repo.Root, "origin.git");
        await new GitRunner().RunAsync(_repo.Root, ["clone", "--bare", "--quiet", _repo.Path, _origin], Ct);
    }

    public async ValueTask DisposeAsync() => await _repo.DisposeAsync();

    [Fact]
    public async Task Baseline_is_run_on_the_base_commit_once_and_then_read_from_the_cache()
    {
        var count = Path.Combine(_repo.Root, "runs.txt");
        var baselines = Baselines();
        var profile = Profile($"-Failed Legacy -Count {count}");

        var first = await baselines.GetAsync(Project(), 5, profile, _repo.BaseCommit, Ct);
        var again = await baselines.GetAsync(Project(), 6, profile, _repo.BaseCommit, Ct);

        Assert.Equal(["T.Legacy"], first.For(GateKind.Unit));
        Assert.Equal(first.For(GateKind.Unit), again.For(GateKind.Unit));
        Assert.Single(File.ReadAllLines(count));

        // Not a .NET repository: no NuGet vulnerabilities to compare with (T-042), and the cache keeps the empty list.
        Assert.Equal((0, 0), (first.Vulnerabilities!.Count, again.Vulnerabilities!.Count));

        // The worktree of the base commit is gone; the base commit had no task file, the run saw the base.
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_repo.Root, "factory", "worktrees", "1")));
    }

    [Fact]
    public async Task Other_gate_settings_or_a_forced_run_compute_it_again()
    {
        var count = Path.Combine(_repo.Root, "runs.txt");
        var baselines = Baselines();

        await baselines.GetAsync(Project(), 5, Profile($"-Failed Legacy -Count {count}"), _repo.BaseCommit, Ct);
        var other = await baselines.GetAsync(Project(), 5, Profile($"-Failed Other -Count {count}"), _repo.BaseCommit, Ct);
        var dryRun = await baselines.RunAsync(Project(), 5, Profile($"-Failed Other -Count {count}"), _repo.BaseCommit, Ct);

        Assert.Equal(["T.Other"], other.For(GateKind.Unit));
        Assert.Equal(3, File.ReadAllLines(count).Length);
        Assert.Equal(PreparationStatus.Ready, dryRun.Preparation);
        Assert.Equal(GateStatus.Failed, dryRun.Gates.Single(g => g.Kind == GateKind.Unit).Status);
    }

    [Fact]
    public async Task Base_commit_that_does_not_build_gives_an_empty_baseline_with_the_reason()
    {
        var profile = Profile("") with { Environment = new EnvironmentSettings { Restore = "echo ok", Build = "exit 3" } };

        var run = await Baselines().RunAsync(Project(), 5, profile, _repo.BaseCommit, Ct);

        Assert.Equal(PreparationStatus.BuildFailed, run.Preparation);
        Assert.Empty(run.Baseline.Failures);
        Assert.Contains("Build failed", run.Baseline.Error, StringComparison.Ordinal);
    }

    private Baselines Baselines() => new(_repo.Options, _repo.Workspaces, _repo.Environment, _repo.Services, _repo.Gates);

    private Project Project() => new(1, "orders-api", "#000000", Scm.GitHub, _origin, "main", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static FactoryProfile Profile(string unitArguments)
    {
        var profile = ProfileLoader.Defaults().Profile!;
        return profile with
        {
            Environment = new EnvironmentSettings { Restore = "echo ok", Build = "echo ok" },
            Acceptance = profile.Acceptance with
            {
                Tests = profile.Acceptance.Tests with
                {
                    Unit = new GateSettings { Command = GateRepo.Tool("gate", unitArguments) },
                    Lint = new GateSettings { Enabled = false },
                },
            },
        };
    }
}
