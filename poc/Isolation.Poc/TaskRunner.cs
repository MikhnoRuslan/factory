using System.Diagnostics;
using Npgsql;

namespace Isolation.Poc;

public enum Strategy
{
    /// <summary>Compose file as written by the project: fixed container_name and host port.</summary>
    Naive,

    /// <summary>Unique compose project per task, rewritten compose with ephemeral ports, port discovery.</summary>
    Factory,
}

public sealed record TaskReport(
    string TaskId,
    Strategy Strategy,
    TimeSpan Worktree,
    TimeSpan Up,
    TimeSpan Tests,
    TimeSpan Down,
    bool UpOk,
    int? HostPort,
    bool TestsOk,
    int UpExitCode,
    int OwnContainers,
    string? Error);

/// <summary>One factory task: worktree + branch, an agent-like commit, services up, integration tests, services down.</summary>
public sealed class TaskRunner(string repo, string runRoot)
{
    public async Task<TaskReport> RunAsync(string taskId, Strategy strategy)
    {
        var worktree = Path.Combine(runRoot, $"wt-{taskId}");
        var sw = Stopwatch.StartNew();
        var add = await Cli.Git(repo, "worktree", "add", "-q", "-b", $"factory/{taskId}", worktree);
        if (!add.Ok)
        {
            return Fail(taskId, strategy, sw.Elapsed, $"worktree add: {add.Output}");
        }

        await File.WriteAllTextAsync(Path.Combine(worktree, "CHANGE.md"), $"change from {taskId}\n");
        await Cli.Git(worktree, "add", "-A");
        await Cli.Git(worktree, "-c", "user.name=agent", "-c", "user.email=agent@local", "commit", "-qm", $"round-1 {taskId}");
        var worktreeTime = sw.Elapsed;

        // --- services up
        string composeFile;
        string[] projectArgs;
        if (strategy == Strategy.Factory)
        {
            var (yaml, _) = ComposeRewriter.Rewrite(await File.ReadAllTextAsync(Path.Combine(worktree, "docker-compose.test.yml")));
            Directory.CreateDirectory(Path.Combine(worktree, ".factory-run"));
            composeFile = Path.Combine(".factory-run", "compose.yml");
            await File.WriteAllTextAsync(Path.Combine(worktree, composeFile), yaml);
            projectArgs = ["-p", ComposeProject(taskId)];
        }
        else
        {
            composeFile = "docker-compose.test.yml";
            projectArgs = ["-p", ComposeProject(taskId)];
        }

        sw.Restart();
        var project = ComposeProject(taskId);
        var up = await Cli.Podman(worktree, ["compose", .. projectArgs, "-f", composeFile, "up", "-d"]);
        // The exit code of podman-compose is not trusted: success means "this task's own container is running".
        var ownContainers = (await ProjectContainersAsync(project, runningOnly: true)).Count;
        int? port = strategy == Strategy.Naive ? FixtureRepo.FixedHostPort : await DiscoverPortAsync(project, 5432);
        var connectionString = $"Host=localhost;Port={port};Username=postgres;Password=test;Database=postgres;Timeout=5";
        var ready = port is not null && await WaitForPostgresAsync(connectionString, TimeSpan.FromSeconds(60));
        var upTime = sw.Elapsed;
        var upOk = ownContainers > 0 && ready;
        var upError = upOk ? null : $"compose up (exit {up.ExitCode}, own containers {ownContainers}): {LastLines(up.Output)}";

        // --- tests (naive mode runs them even if its own db failed to start, to show what happens on a shared port)
        sw.Restart();
        var tests = await Cli.RunAsync("dotnet", ["test", "Fixture.Tests", "--nologo", "-v", "q"], worktree,
            new Dictionary<string, string> { ["TEST_PG"] = connectionString, ["TASK_ID"] = taskId },
            TimeSpan.FromMinutes(5));
        var testsTime = sw.Elapsed;

        // --- services down: force-remove the project's containers with their anonymous volumes, then the network
        sw.Restart();
        var containers = await ProjectContainersAsync(project, runningOnly: false);
        if (containers.Count > 0)
        {
            await Cli.Podman(worktree, ["rm", "-f", "-v", .. containers]);
        }

        await Cli.Podman(worktree, ["compose", .. projectArgs, "-f", composeFile, "down", "-v"]);
        var downTime = sw.Elapsed;

        var error = upError ?? (tests.Ok ? null : $"tests: {ExtractAssertion(tests.Output)}");
        if (upError is not null && !tests.Ok)
        {
            error += $" | tests: {ExtractAssertion(tests.Output)}";
        }

        return new TaskReport(taskId, strategy, worktreeTime, upTime, testsTime, downTime, upOk, port, tests.Ok,
            up.ExitCode, ownContainers, error);
    }

    private static async Task<List<string>> ProjectContainersAsync(string project, bool runningOnly)
    {
        string[] args = runningOnly
            ? ["ps", "-q", "--filter", $"label=io.podman.compose.project={project}"]
            : ["ps", "-a", "-q", "--filter", $"label=io.podman.compose.project={project}"];
        var result = await Cli.Podman(".", args);
        return result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    public static string ComposeProject(string taskId) => $"factory-{taskId}".ToLowerInvariant();

    private static async Task<int?> DiscoverPortAsync(string project, int containerPort)
    {
        var names = await Cli.Podman(".", "ps", "--filter", $"label=io.podman.compose.project={project}", "--format", "{{.Names}}");
        var container = names.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (container is null)
        {
            return null;
        }

        var mapping = await Cli.Podman(".", "port", container, $"{containerPort}/tcp");
        var hostPort = mapping.Stdout.Trim().Split('\n')[0].Split(':')[^1];
        return int.TryParse(hostPort, out var p) ? p : null;
    }

    private static async Task<bool> WaitForPostgresAsync(string connectionString, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync();
                return true;
            }
            catch (Exception)
            {
                await Task.Delay(500);
            }
        }

        return false;
    }

    private static TaskReport Fail(string taskId, Strategy strategy, TimeSpan elapsed, string error) =>
        new(taskId, strategy, elapsed, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false, null, false, -1, 0, error);

    private static string LastLines(string text) =>
        string.Join(" / ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.Contains("compose provider") && !l.StartsWith("[")).TakeLast(2));

    private static string ExtractAssertion(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("Assert.") || l.Contains("Expected:") || l.Contains("Exception"));
        return line ?? LastLines(output);
    }
}
