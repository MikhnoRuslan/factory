using System.Text.Json;
using Npgsql;

namespace Orchestrator.Poc;

/// <summary>
/// A step worker. Executes steps with a fake agent: the verdict comes from the task scenario, the duration is random.
/// With dieOnClaim it exits the process in the middle of that claim, without completing it (simulated crash).
/// With stallOnClaim it freezes on that claim without heartbeats for longer than the lease (GC pause, network
/// partition), then tries to commit: the result must be discarded because another worker took the step over.
/// </summary>
public sealed class Worker(NpgsqlDataSource db, Engine engine, string id, int? dieOnClaim, int? stallOnClaim,
    TimeSpan heartbeat, TimeSpan lease)
{
    private int _claims;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Log("started");
        while (!cancellationToken.IsCancellationRequested)
        {
            var claim = await engine.ClaimAsync(id);
            if (claim is null)
            {
                await Task.Delay(200, cancellationToken);
                continue;
            }

            _claims++;
            Log($"task {claim.TaskId} {claim.Step} attempt {claim.Attempt}");
            var verdict = await VerdictAsync(claim);

            if (_claims == stallOnClaim)
            {
                Log($"STALL on task {claim.TaskId} {claim.Step}, no heartbeats for {lease + lease}");
                await Task.Delay(lease + lease, cancellationToken);
                var late = await engine.CompleteAsync(claim, id, verdict);
                Log(late ? "late commit ACCEPTED (bug!)" : "late commit rejected, lease was lost");
                continue;
            }

            using var stepCts = new CancellationTokenSource();
            var heartbeatTask = HeartbeatLoopAsync(claim, stepCts.Token);
            var duration = TimeSpan.FromMilliseconds(Random.Shared.Next(300, 1200));

            if (_claims == dieOnClaim)
            {
                await Task.Delay(duration / 2, cancellationToken);
                Log($"CRASH in the middle of task {claim.TaskId} {claim.Step}");
                Environment.Exit(99);
            }

            await Task.Delay(duration, cancellationToken);
            await stepCts.CancelAsync();
            await heartbeatTask;

            var committed = await engine.CompleteAsync(claim, id, verdict);
            Log(committed ? $"task {claim.TaskId} {claim.Step} -> {verdict}" : $"task {claim.TaskId} {claim.Step} LOST LEASE, result discarded");
        }
    }

    private async Task HeartbeatLoopAsync(ClaimedStep claim, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(heartbeat, token);
                await engine.HeartbeatAsync(claim, id);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Deterministic fake agent: N-th run of a step for a task gets the N-th scripted verdict, retries included.</summary>
    private async Task<string> VerdictAsync(ClaimedStep claim)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT t.scenario::text,
                   (SELECT count(*) FROM step_runs r
                    WHERE r.task_id = t.id AND r.step = @step AND r.status = 'succeeded' AND r.id < @run)
            FROM tasks t WHERE t.id = @task
            """);
        cmd.Parameters.AddWithValue("step", claim.Step.ToString());
        cmd.Parameters.AddWithValue("run", claim.StepRunId);
        cmd.Parameters.AddWithValue("task", claim.TaskId);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        var verdicts = JsonSerializer.Deserialize<Dictionary<string, string[]>>(reader.GetString(0))!;
        return new Scenario(verdicts).VerdictFor(claim.Step, (int)reader.GetInt64(1));
    }

    private void Log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{id}] {message}");
}
