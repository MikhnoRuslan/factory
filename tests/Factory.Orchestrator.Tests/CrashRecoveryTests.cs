using System.Collections.Concurrent;
using System.Diagnostics;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Testing;

namespace Factory.Orchestrator.Tests;

/// <summary>
/// The PoC-3 scenario on the real queue: 7 tasks in 2 projects, several workers. One worker dies in the middle of a
/// step, one is killed from outside, one stalls longer than its lease and then tries to commit. A simulated human
/// answers questions and approves plans. Every task must follow the simulated route, no step may count twice, and a
/// project never runs more than its limit.
/// </summary>
public sealed class CrashRecoveryTests(PostgresFixture postgres) : OrchestratorTest(postgres)
{
    private static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan HeartbeatTime = TimeSpan.FromMilliseconds(300);

    protected override TimeSpan Lease => LeaseTime;

    private static readonly (string Project, string Title, TaskSource Source, Func<StepRef, int, StepVerdict> Verdicts)[] Scenarios =
    [
        ("alpha", "happy path from Jira", TaskSource.Jira, (s, _) => RouteSimulator.Success(s)),
        ("alpha", "manual task, critic rejects twice", TaskSource.Manual, (s, run) => s.Kind == StepKind.Critic && run < 2 ? StepVerdict.Reject : RouteSimulator.Success(s)),
        ("alpha", "critic rejects 3 times, judge decides", TaskSource.Jira, (s, _) => s.Kind == StepKind.Critic ? StepVerdict.Reject : RouteSimulator.Success(s)),
        ("alpha", "acceptance fails twice, fixed", TaskSource.Jira, (s, run) => s.Kind == StepKind.Acceptance && run < 2 ? StepVerdict.Fail : RouteSimulator.Success(s)),
        ("beta", "critic rejects 3 times, judge undecided", TaskSource.Jira, (s, _) => s.Kind switch
        {
            StepKind.Critic => StepVerdict.Reject,
            StepKind.Judge => StepVerdict.Undecided,
            _ => RouteSimulator.Success(s),
        }),
        ("beta", "manual task with questions", TaskSource.Manual, (s, run) => s.Kind == StepKind.Refinement && run == 0 ? StepVerdict.Questions : RouteSimulator.Success(s)),
        ("beta", "acceptance never passes", TaskSource.GitHub, (s, _) => s.Kind == StepKind.Acceptance ? StepVerdict.Fail : RouteSimulator.Success(s)),
    ];

    [Fact]
    public async Task Tasks_survive_crashed_killed_and_stalled_workers_without_double_counting()
    {
        var projects = new Dictionary<string, long>
        {
            ["alpha"] = await ProjectAsync("alpha", "tasks: { max_parallel: 2 }"),
            ["beta"] = await ProjectAsync("beta", "tasks: { max_parallel: 2 }"),
        };
        var pipeline = new TaskPipeline(new PipelineOptions());
        var expected = new Dictionary<long, SimulatedRoute>();
        var verdicts = new Dictionary<long, Func<StepRef, int, StepVerdict>>();
        foreach (var (project, title, source, scenario) in Scenarios)
        {
            var id = await TaskAsync(projects[project], source, title);
            expected[id] = RouteSimulator.Run(pipeline, source, scenario);
            verdicts[id] = scenario;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var killW3 = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var events = new ConcurrentQueue<string>();
        var workers = new List<Task>
        {
            new FakeWorker(this, "w1", verdicts, events) { AbandonOnClaim = 3 }.RunAsync(stop.Token),
            new FakeWorker(this, "w2", verdicts, events) { StallOnClaim = 4 }.RunAsync(stop.Token),
            new FakeWorker(this, "w3", verdicts, events).RunAsync(killW3.Token),
        };

        var maxRunning = new Dictionary<long, long>();
        var stopwatch = Stopwatch.StartNew();
        var killed = false;
        while (stopwatch.Elapsed < TimeSpan.FromMinutes(2))
        {
            await Orchestrator.RunOnceAsync(Ct);
            await SampleRunningAsync(maxRunning);
            await HumanAsync();

            if (!killed && stopwatch.Elapsed > TimeSpan.FromSeconds(2))
            {
                // Killed from outside: the worker stops mid-step without a word; a fresh one takes its place.
                await killW3.CancelAsync();
                killed = true;
                workers.Add(new FakeWorker(this, "w4", verdicts, events).RunAsync(stop.Token));
            }

            if (await ScalarAsync("SELECT count(*) FROM tasks WHERE status IN ('queued', 'running', 'paused')") == 0)
            {
                break;
            }

            await Task.Delay(50, Ct);
        }

        await stop.CancelAsync();
        await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default)));

        foreach (var (id, route) in expected)
        {
            var task = await GetTaskAsync(id);
            var path = (await StepRunsAsync(id)).Where(r => r.Status == StepRunStatus.Succeeded).Select(r => r.Step).ToList();
            Assert.True(route.Path.SequenceEqual(path), $"{task.Title}: {string.Join(" > ", path)} != {string.Join(" > ", route.Path)}");
            switch (route.Final)
            {
                case Decision.Done:
                    Assert.Equal(FactoryTaskStatus.Done, task.Status);
                    break;
                case Decision.Stopped stopped:
                    Assert.Equal((FactoryTaskStatus.WaitingHuman, stopped.Reason.Code), (task.Status, task.StopCode!.Value));
                    break;
            }
        }

        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM (SELECT step_run_id FROM step_executions WHERE outcome = 'committed' GROUP BY step_run_id HAVING count(*) > 1) x"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM step_runs r WHERE r.status = 'succeeded' AND NOT EXISTS (SELECT 1 FROM step_executions e WHERE e.step_run_id = r.id AND e.outcome = 'committed')"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM step_runs WHERE status IN ('queued', 'running')"));
        Assert.True(await ScalarAsync("SELECT count(*) FROM step_runs WHERE attempt > 1") >= 2, "the abandoned and the killed steps were reclaimed");
        Assert.True(await ScalarAsync("SELECT count(*) FROM step_executions WHERE outcome = 'lost_lease'") >= 1, "the stalled worker's late result was rejected");
        Assert.Contains(events, e => e.StartsWith("w2 late commit rejected", StringComparison.Ordinal));
        Assert.All(maxRunning.Values, max => Assert.True(max <= 2, $"a project ran {max} tasks at once"));
    }

    private async Task SampleRunningAsync(Dictionary<long, long> maxRunning)
    {
        await using var command = DataSource.CreateCommand("SELECT project_id, count(*) FROM tasks WHERE status = 'running' GROUP BY project_id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            maxRunning[reader.GetInt64(0)] = Math.Max(maxRunning.GetValueOrDefault(reader.GetInt64(0)), reader.GetInt64(1));
        }
    }

    /// <summary>The human answers every question and approves every plan; STOP decisions are left waiting.</summary>
    private async Task HumanAsync()
    {
        await using var command = DataSource.CreateCommand(
            """
            SELECT id, waiting_kind FROM tasks t
            WHERE status = 'waiting_human' AND waiting_kind IN ('answers', 'plan_approval')
              AND NOT EXISTS (SELECT 1 FROM human_actions a WHERE a.task_id = t.id AND a.consumed_at IS NULL)
            """);
        var waiting = new List<(long Id, string Kind)>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                waiting.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        foreach (var (id, kind) in waiting)
        {
            await ActAsync(id, kind == "answers" ? HumanActionKind.AnswerQuestions : HumanActionKind.ApprovePlan,
                kind == "answers" ? new System.Text.Json.Nodes.JsonObject { ["answers"] = new System.Text.Json.Nodes.JsonObject() } : null);
        }
    }

    /// <summary>
    /// A worker with a scripted agent: the n-th successful run of a step for a task gets the n-th verdict, retries
    /// included. AbandonOnClaim drops that claim mid-step like a crashed process; StallOnClaim freezes without
    /// heartbeats for two leases and then tries to commit.
    /// </summary>
    private sealed class FakeWorker(
        OrchestratorTest test, string id, IReadOnlyDictionary<long, Func<StepRef, int, StepVerdict>> verdicts, ConcurrentQueue<string> events)
    {
        private int _claims;

        public int? AbandonOnClaim { get; init; }
        public int? StallOnClaim { get; init; }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var broker = test.Broker;
            while (!cancellationToken.IsCancellationRequested)
            {
                var claim = await broker.ClaimAsync(id, AllExecutors, cancellationToken);
                if (claim is null)
                {
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                _claims++;
                var verdict = verdicts[claim.TaskId](claim.Step, await SucceededRunsAsync(claim));
                if (_claims == AbandonOnClaim)
                {
                    events.Enqueue($"{id} abandoned {claim.Step} of task {claim.TaskId}");
                    continue;
                }

                if (_claims == StallOnClaim)
                {
                    await Task.Delay(LeaseTime * 2, cancellationToken);
                    var late = await broker.CompleteAsync(claim, id, verdict, cancellationToken: cancellationToken);
                    events.Enqueue(late ? $"{id} late commit ACCEPTED" : $"{id} late commit rejected");
                    continue;
                }

                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var heartbeat = HeartbeatAsync(broker, claim, step.Token);
                await Task.Delay(Random.Shared.Next(30, 120), cancellationToken);
                await step.CancelAsync();
                await heartbeat;
                await broker.CompleteAsync(claim, id, verdict, cancellationToken: cancellationToken);
            }
        }

        private async Task HeartbeatAsync(StepBroker broker, ClaimedStep claim, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(HeartbeatTime, cancellationToken);
                    await broker.HeartbeatAsync(claim, id, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task<int> SucceededRunsAsync(ClaimedStep claim)
        {
            await using var command = test.DataSource.CreateCommand(
                """
                SELECT count(*) FROM step_runs
                WHERE task_id = @task AND kind = @kind AND name = (SELECT name FROM step_runs WHERE id = @run)
                  AND status = 'succeeded' AND id < @run
                """);
            command.Parameters.AddWithValue("task", claim.TaskId);
            command.Parameters.AddWithValue("kind", Data.DbValues.StepKind.ToDb(claim.Step.Kind));
            command.Parameters.AddWithValue("run", claim.StepRunId);
            return (int)(long)(await command.ExecuteScalarAsync())!;
        }
    }
}
