using System.Diagnostics;
using Isolation.Poc;

// Usage: dotnet run -- [all|naive|factory|git]
var scenario = args.FirstOrDefault() ?? "all";
var runRoot = Path.Combine(Path.GetTempPath(), "factory-poc2", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
var repo = await FixtureRepo.CreateAsync(Path.Combine(runRoot, "repo"));
var runner = new TaskRunner(repo, runRoot);
var lines = new List<string>();
var failures = new List<string>();

var before = await PodmanResourcesAsync();

if (scenario is "all" or "naive")
{
    var reports = await RunPairAsync(Strategy.Naive, "naive-a", "naive-b");
    var bothOk = reports.All(r => r.UpOk && r.TestsOk);
    lines.Add($"Naive (fixed container_name and port): {(bothOk ? "no conflict (unexpected)" : "conflict, as expected")}");
}

if (scenario is "all" or "factory")
{
    var reports = await RunPairAsync(Strategy.Factory, "task-a", "task-b");
    var bothOk = reports.All(r => r.UpOk && r.TestsOk);
    var distinctPorts = reports.Select(r => r.HostPort).Distinct().Count() == reports.Length;
    lines.Add($"Factory (own compose project, ephemeral ports): {(bothOk && distinctPorts ? "both tasks isolated" : "FAILED")}");
    if (!bothOk || !distinctPorts)
    {
        failures.Add("factory strategy did not isolate the two tasks");
    }
}

if (scenario is "all" or "git")
{
    lines.Add(await GitStressAsync());
}

await Task.Delay(1000);
var after = await PodmanResourcesAsync();
var leaked = after.Except(before).ToList();
lines.Add($"Leftover containers/networks/volumes: {(leaked.Count == 0 ? "none" : string.Join(", ", leaked))}");
if (leaked.Count > 0)
{
    failures.Add("podman resources leaked");
}

Console.WriteLine();
Console.WriteLine("==================== SUMMARY ====================");
lines.ForEach(Console.WriteLine);
Console.WriteLine($"Run directory: {runRoot}");
Console.WriteLine(failures.Count == 0 ? "RESULT: PASS" : "RESULT: FAIL\n  " + string.Join("\n  ", failures));
return failures.Count == 0 ? 0 : 1;

async Task<TaskReport[]> RunPairAsync(Strategy strategy, string first, string second)
{
    Console.WriteLine($"> {strategy}: two tasks in parallel...");
    var stopwatch = Stopwatch.StartNew();
    var reports = await Task.WhenAll(runner.RunAsync(first, strategy), runner.RunAsync(second, strategy));
    Console.WriteLine($"  wall time {stopwatch.Elapsed.TotalSeconds:F1}s");
    foreach (var r in reports)
    {
        Console.WriteLine(
            $"  {r.TaskId,-8} port {r.HostPort,-6} up {(r.UpOk ? "ok  " : "FAIL")} (exit {r.UpExitCode}, own {r.OwnContainers}) tests {(r.TestsOk ? "ok  " : "FAIL")} " +
            $"| worktree {r.Worktree.TotalSeconds:F1}s up {r.Up.TotalSeconds:F1}s tests {r.Tests.TotalSeconds:F1}s down {r.Down.TotalSeconds:F1}s");
        if (r.Error is not null)
        {
            Console.WriteLine($"           {r.Error}");
        }
    }

    return reports;
}

async Task<string> GitStressAsync()
{
    Console.WriteLine("> git: 2 worktrees, 25 commits each, in parallel...");
    var trees = new[] { "stress-a", "stress-b" };
    foreach (var t in trees)
    {
        await Cli.Git(repo, "worktree", "add", "-q", "-b", $"factory/{t}", Path.Combine(runRoot, $"wt-{t}"));
    }

    var results = await Task.WhenAll(trees.Select(async t =>
    {
        var dir = Path.Combine(runRoot, $"wt-{t}");
        var failed = 0;
        for (var i = 0; i < 25; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "STRESS.md"), $"{t} {i}\n");
            var add = await Cli.Git(dir, "add", "-A");
            var commit = await Cli.Git(dir, "-c", "user.name=agent", "-c", "user.email=agent@local", "commit", "-qm", $"{t} {i}");
            if (!add.Ok || !commit.Ok)
            {
                failed++;
                Console.WriteLine($"  {t} #{i}: {(add.Ok ? commit.Output : add.Output)}");
            }
        }

        var count = await Cli.Git(dir, "rev-list", "--count", "HEAD");
        return (Tree: t, Failed: failed, Commits: count.Stdout.Trim());
    }));

    var totalFailed = results.Sum(r => r.Failed);
    if (totalFailed > 0)
    {
        failures.Add($"{totalFailed} parallel git operations failed");
    }

    return $"Parallel commits in 2 worktrees: {totalFailed} failures ({string.Join(", ", results.Select(r => $"{r.Tree} HEAD has {r.Commits} commits"))})";
}

static async Task<HashSet<string>> PodmanResourcesAsync()
{
    var set = new HashSet<string>();
    foreach (var (kind, args) in new[]
             {
                 ("container", new[] { "ps", "-a", "--format", "{{.Names}}" }),
                 ("network", new[] { "network", "ls", "--format", "{{.Name}}" }),
                 ("volume", new[] { "volume", "ls", "--format", "{{.Name}}" }),
             })
    {
        var result = await Cli.Podman(".", args);
        foreach (var name in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add($"{kind}:{name}");
        }
    }

    return set;
}
