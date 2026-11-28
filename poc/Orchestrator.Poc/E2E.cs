using System.Diagnostics;
using Npgsql;

namespace Orchestrator.Poc;

/// <summary>
/// End-to-end check: 7 tasks in 2 projects, 3 worker processes. One worker crashes mid-step by itself,
/// another is killed from outside and replaced. A simulated human answers questions and approves plans.
/// Then the DB state is checked against the in-memory expected route of every task.
/// </summary>
public static class E2E
{
    private static readonly (string Project, string Title, string Source, Dictionary<string, string[]> Verdicts)[] Tasks =
    [
        ("alpha", "happy path from Jira", "jira", new()),
        ("alpha", "manual task, critic rejects twice", "manual", new() { ["Critic"] = ["reject", "reject", "accept"] }),
        ("alpha", "critic rejects 3 times, judge decides", "jira", new() { ["Critic"] = ["reject"], ["Judge"] = ["decided"] }),
        ("alpha", "acceptance fails twice, fixed", "jira", new() { ["Acceptance"] = ["fail", "fail", "pass"] }),
        ("beta", "critic rejects 3 times, judge undecided", "jira", new() { ["Critic"] = ["reject"], ["Judge"] = ["undecided"] }),
        ("beta", "manual task with questions", "manual", new() { ["Refinement"] = ["questions"] }),
        ("beta", "acceptance never passes", "github", new() { ["Acceptance"] = ["fail"] }),
    ];

    public static async Task<int> RunAsync(NpgsqlDataSource db, Engine engine, PipelineOptions options, int maxActive)
    {
        var logDir = Path.Combine(AppContext.BaseDirectory, "runs", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(logDir);

        await Schema.ResetAsync(db);
        var expected = new Dictionary<long, (IReadOnlyList<Step> Path, string Status)>();
        foreach (var t in Tasks)
        {
            var scenario = new Scenario(t.Verdicts);
            var sim = Pipeline.Simulate(scenario, t.Source, options);
            var id = await engine.CreateTaskAsync(t.Project, t.Title, t.Source, scenario, sim.FinalStatus);
            expected[id] = sim;
        }

        var stopwatch = Stopwatch.StartNew();
        var workers = new List<Process>
        {
            StartWorker("w1", logDir, dieOnClaim: 3),
            StartWorker("w2", logDir, stallOnClaim: 4),
            StartWorker("w3", logDir),
        };

        var maxActiveSeen = new Dictionary<string, long>();
        var killedW3 = false;
        var humanActions = 0;
        var deadline = TimeSpan.FromMinutes(4);

        while (stopwatch.Elapsed < deadline)
        {
            await SampleActiveAsync(db, maxActiveSeen);

            if (!killedW3 && stopwatch.Elapsed > TimeSpan.FromSeconds(6))
            {
                workers[2].Kill(entireProcessTree: true);
                killedW3 = true;
                Console.WriteLine($"{stopwatch.Elapsed.TotalSeconds,6:F1}s  killed w3 from outside, starting w4");
                workers.Add(StartWorker("w4", logDir));
            }

            foreach (var waiting in await WaitingHumanAsync(db))
            {
                await engine.ResolveHumanAsync(waiting, "simulated-human");
                humanActions++;
            }

            if (await OpenTasksAsync(db) == 0)
            {
                break;
            }

            await Task.Delay(200);
        }

        var elapsed = stopwatch.Elapsed;
        foreach (var worker in workers.Where(w => !w.HasExited))
        {
            worker.Kill(entireProcessTree: true);
        }

        return await VerifyAsync(db, expected, maxActiveSeen, maxActive, humanActions, elapsed, logDir);
    }

    private static async Task<int> VerifyAsync(NpgsqlDataSource db, Dictionary<long, (IReadOnlyList<Step> Path, string Status)> expected,
        Dictionary<string, long> maxActiveSeen, int maxActive, int humanActions, TimeSpan elapsed, string logDir)
    {
        var failures = new List<string>();
        Console.WriteLine();
        Console.WriteLine("==================== TASKS ====================");
        foreach (var (taskId, exp) in expected)
        {
            var (title, status, reason) = await TaskAsync(db, taskId);
            var path = await PathAsync(db, taskId);
            var pathOk = path.SequenceEqual(exp.Path);
            var statusOk = status == exp.Status;
            if (!pathOk || !statusOk)
            {
                failures.Add($"task {taskId}: status {status} (expected {exp.Status}), path match {pathOk}");
            }

            Console.WriteLine($"{(pathOk && statusOk ? "OK  " : "FAIL")} #{taskId} {title,-42} {status,-8} {reason}");
            Console.WriteLine($"      {string.Join(" > ", path)}");
        }

        var doubleCommits = await LongAsync(db,
            "SELECT count(*) FROM (SELECT step_run_id FROM step_executions WHERE outcome = 'committed' GROUP BY step_run_id HAVING count(*) > 1) x");
        var uncommittedSucceeded = await LongAsync(db,
            "SELECT count(*) FROM step_runs r WHERE r.status = 'succeeded' AND NOT EXISTS (SELECT 1 FROM step_executions e WHERE e.step_run_id = r.id AND e.outcome = 'committed')");
        var reclaimed = await LongAsync(db, "SELECT count(*) FROM step_runs WHERE attempt > 1");
        var killedExecutions = await LongAsync(db, "SELECT count(*) FROM step_executions WHERE finished_at IS NULL");
        var lostLease = await LongAsync(db, "SELECT count(*) FROM step_executions WHERE outcome = 'lost_lease'");
        var leftovers = await LongAsync(db, "SELECT count(*) FROM step_runs WHERE status <> 'succeeded'");
        var events = await LongAsync(db, "SELECT count(*) FROM task_events");

        if (doubleCommits > 0) failures.Add($"{doubleCommits} step runs committed twice");
        if (uncommittedSucceeded > 0) failures.Add($"{uncommittedSucceeded} succeeded step runs without a committed execution");
        if (reclaimed == 0) failures.Add("no step was reclaimed after a crash");
        if (lostLease == 0) failures.Add("the stalled worker's late result was not rejected (no lost_lease)");
        if (leftovers > 0) failures.Add($"{leftovers} step runs left unfinished");
        foreach (var (project, max) in maxActiveSeen.Where(p => p.Value > maxActive))
        {
            failures.Add($"project {project} had {max} active tasks (limit {maxActive})");
        }

        Console.WriteLine();
        Console.WriteLine("==================== INVARIANTS ====================");
        Console.WriteLine($"  finished in              : {elapsed.TotalSeconds:F1}s");
        Console.WriteLine($"  step runs committed twice: {doubleCommits}");
        Console.WriteLine($"  succeeded w/o commit     : {uncommittedSucceeded}");
        Console.WriteLine($"  reclaimed after crash    : {reclaimed} step runs ({killedExecutions} executions died mid-step)");
        Console.WriteLine($"  results discarded (lease): {lostLease}");
        Console.WriteLine($"  unfinished step runs     : {leftovers}");
        Console.WriteLine($"  max active per project   : {string.Join(", ", maxActiveSeen.Select(p => $"{p.Key}={p.Value}"))} (limit {maxActive})");
        Console.WriteLine($"  human actions            : {humanActions}");
        Console.WriteLine($"  events written           : {events}");
        Console.WriteLine($"  worker logs              : {logDir}");
        Console.WriteLine();
        Console.WriteLine(failures.Count == 0 ? "RESULT: PASS" : "RESULT: FAIL\n  " + string.Join("\n  ", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    private static Process StartWorker(string id, string logDir, int? dieOnClaim = null, int? stallOnClaim = null)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "worker", "--id", id })
        {
            psi.ArgumentList.Add(arg);
        }

        if (dieOnClaim is { } n)
        {
            psi.ArgumentList.Add("--die-on-claim");
            psi.ArgumentList.Add(n.ToString());
        }

        if (stallOnClaim is { } s)
        {
            psi.ArgumentList.Add("--stall-on-claim");
            psi.ArgumentList.Add(s.ToString());
        }

        var process = Process.Start(psi)!;
        var log = new StreamWriter(Path.Combine(logDir, $"{id}.log")) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) log.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) log.WriteLine("ERR " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task SampleActiveAsync(NpgsqlDataSource db, Dictionary<string, long> maxSeen)
    {
        await using var cmd = db.CreateCommand("SELECT project, count(*) FROM tasks WHERE status = 'active' GROUP BY project");
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var (project, count) = (reader.GetString(0), reader.GetInt64(1));
            maxSeen[project] = Math.Max(maxSeen.GetValueOrDefault(project), count);
        }
    }

    private static async Task<List<long>> WaitingHumanAsync(NpgsqlDataSource db)
    {
        var ids = new List<long>();
        await using var cmd = db.CreateCommand("SELECT id FROM tasks WHERE status = 'waiting_human'");
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static Task<long> OpenTasksAsync(NpgsqlDataSource db) =>
        LongAsync(db, "SELECT count(*) FROM tasks WHERE status NOT IN ('done', 'stopped')");

    private static async Task<(string Title, string Status, string? Reason)> TaskAsync(NpgsqlDataSource db, long id)
    {
        await using var cmd = db.CreateCommand("SELECT title, status, stop_reason FROM tasks WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static async Task<List<Step>> PathAsync(NpgsqlDataSource db, long taskId)
    {
        var path = new List<Step>();
        await using var cmd = db.CreateCommand("SELECT step FROM step_runs WHERE task_id = @id AND status = 'succeeded' ORDER BY id");
        cmd.Parameters.AddWithValue("id", taskId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            path.Add(Enum.Parse<Step>(reader.GetString(0)));
        }

        return path;
    }

    private static async Task<long> LongAsync(NpgsqlDataSource db, string sql)
    {
        await using var cmd = db.CreateCommand(sql);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
