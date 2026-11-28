using System.Text.Json;
using Npgsql;

namespace Orchestrator.Poc;

public sealed record ClaimedStep(long StepRunId, long TaskId, Step Step, int Attempt, long ExecutionId);

/// <summary>
/// The orchestrator core on PostgreSQL. All state changes of a task happen in one transaction together with
/// finishing the step that caused them, so a crash at any point leaves either the old or the new state.
/// </summary>
public sealed class Engine(NpgsqlDataSource db, PipelineOptions options, int maxActivePerProject, TimeSpan lease)
{
    public async Task<long> CreateTaskAsync(string project, string title, string source, Scenario scenario, string expected)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var id = await ScalarAsync<long>(conn, tx,
            """
            INSERT INTO tasks (project, title, source, status, next_step, scenario, expected)
            VALUES (@project, @title, @source, 'pending', @step, @scenario::jsonb, @expected) RETURNING id
            """,
            ("project", project), ("title", title), ("source", source), ("step", Pipeline.FirstStep.ToString()),
            ("scenario", JsonSerializer.Serialize(scenario.Verdicts)), ("expected", expected));
        await EventAsync(conn, tx, id, "created", null, $"{source}: {title}", null);
        await AdmitAsync(conn, tx, project);
        await tx.CommitAsync();
        return id;
    }

    /// <summary>Takes one queued step, or one whose lease expired (its worker died), and leases it to the worker.</summary>
    public async Task<ClaimedStep?> ClaimAsync(string worker)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand(
            """
            WITH candidate AS (
                SELECT id FROM step_runs
                WHERE status = 'queued' OR (status = 'running' AND lease_until < clock_timestamp())
                ORDER BY id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE step_runs s
            SET status = 'running', attempt = s.attempt + 1, lease_owner = @worker,
                lease_until = clock_timestamp() + @lease
            FROM candidate WHERE s.id = candidate.id
            RETURNING s.id, s.task_id, s.step, s.attempt
            """, conn, tx);
        cmd.Parameters.AddWithValue("worker", worker);
        cmd.Parameters.AddWithValue("lease", lease);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        var (runId, taskId, step, attempt) =
            (reader.GetInt64(0), reader.GetInt64(1), Enum.Parse<Step>(reader.GetString(2)), reader.GetInt32(3));
        await reader.CloseAsync();

        var executionId = await ScalarAsync<long>(conn, tx,
            "INSERT INTO step_executions (step_run_id, worker, attempt) VALUES (@run, @worker, @attempt) RETURNING id",
            ("run", runId), ("worker", worker), ("attempt", attempt));
        await EventAsync(conn, tx, taskId, attempt == 1 ? "claimed" : "reclaimed", step, $"attempt {attempt}", worker);
        await tx.CommitAsync();
        return new ClaimedStep(runId, taskId, step, attempt, executionId);
    }

    public async Task<bool> HeartbeatAsync(ClaimedStep claim, string worker)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE step_runs SET lease_until = clock_timestamp() + @lease
            WHERE id = @id AND lease_owner = @worker AND status = 'running'
            """);
        cmd.Parameters.AddWithValue("lease", lease);
        cmd.Parameters.AddWithValue("id", claim.StepRunId);
        cmd.Parameters.AddWithValue("worker", worker);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Records the verdict and advances the task in one transaction. Returns false if the lease was lost.</summary>
    public async Task<bool> CompleteAsync(ClaimedStep claim, string worker, string verdict)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var finished = await ExecuteAsync(conn, tx,
            """
            UPDATE step_runs SET status = 'succeeded', verdict = @verdict, finished_at = clock_timestamp()
            WHERE id = @id AND lease_owner = @worker AND status = 'running'
            """,
            ("verdict", verdict), ("id", claim.StepRunId), ("worker", worker));
        if (finished == 0)
        {
            await tx.RollbackAsync();
            await MarkExecutionAsync(claim.ExecutionId, "lost_lease");
            return false;
        }

        await using (var load = new NpgsqlCommand(
                         "SELECT project, source, critic_round, fix_count, in_fix FROM tasks WHERE id = @id FOR UPDATE", conn, tx))
        {
            load.Parameters.AddWithValue("id", claim.TaskId);
            await using var reader = await load.ExecuteReaderAsync();
            await reader.ReadAsync();
            var project = reader.GetString(0);
            var state = new TaskState(reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetBoolean(4));
            await reader.CloseAsync();

            await EventAsync(conn, tx, claim.TaskId, "step_completed", claim.Step, verdict, worker);
            var decision = Pipeline.Decide(claim.Step, verdict, state, options);
            await ApplyAsync(conn, tx, claim.TaskId, project, decision, worker);
        }

        await ExecuteAsync(conn, tx,
            "UPDATE step_executions SET finished_at = clock_timestamp(), outcome = 'committed' WHERE id = @id",
            ("id", claim.ExecutionId));
        await tx.CommitAsync();
        return true;
    }

    /// <summary>A human answered questions or approved the plan: the task goes back to the admission queue.</summary>
    public async Task ResolveHumanAsync(long taskId, string who)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var project = await ScalarAsync<string>(conn, tx,
            """
            UPDATE tasks SET status = 'pending', waiting_kind = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND status = 'waiting_human' RETURNING project
            """, ("id", taskId));
        if (project is not null)
        {
            await EventAsync(conn, tx, taskId, "human_resolved", null, null, who);
            await AdmitAsync(conn, tx, project);
        }

        await tx.CommitAsync();
    }

    private async Task ApplyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long taskId, string project, Decision decision, string worker)
    {
        var s = decision.State;
        switch (decision)
        {
            case Decision.Next next:
                await UpdateTaskAsync(conn, tx, taskId, "active", null, null, null, s);
                await ExecuteAsync(conn, tx, "INSERT INTO step_runs (task_id, step, status) VALUES (@task, @step, 'queued')",
                    ("task", taskId), ("step", next.Step.ToString()));
                await EventAsync(conn, tx, taskId, "enqueued", next.Step, null, worker);
                break;
            case Decision.WaitHuman wait:
                await UpdateTaskAsync(conn, tx, taskId, "waiting_human", wait.ResumeStep.ToString(), wait.Kind, null, s);
                await EventAsync(conn, tx, taskId, "waiting_human", null, wait.Kind, worker);
                break;
            case Decision.Done:
                await UpdateTaskAsync(conn, tx, taskId, "done", null, null, null, s);
                await EventAsync(conn, tx, taskId, "done", null, null, worker);
                break;
            case Decision.Stopped stopped:
                await UpdateTaskAsync(conn, tx, taskId, "stopped", null, null, stopped.Reason, s);
                await EventAsync(conn, tx, taskId, "stopped", null, stopped.Reason, worker);
                break;
        }

        await AdmitAsync(conn, tx, project);
    }

    /// <summary>Activates pending tasks of a project while it has fewer than the allowed number of active tasks.</summary>
    private async Task AdmitAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string project)
    {
        await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtext(@project))", ("project", project));
        var active = await ScalarAsync<long>(conn, tx,
            "SELECT count(*) FROM tasks WHERE project = @project AND status = 'active'", ("project", project));
        var free = maxActivePerProject - (int)active;
        if (free <= 0)
        {
            return;
        }

        var admitted = new List<(long Id, string Step)>();
        await using (var cmd = new NpgsqlCommand(
                         """
                         UPDATE tasks SET status = 'active', updated_at = clock_timestamp()
                         WHERE id IN (SELECT id FROM tasks WHERE project = @project AND status = 'pending' ORDER BY id LIMIT @free)
                         RETURNING id, next_step
                         """, conn, tx))
        {
            cmd.Parameters.AddWithValue("project", project);
            cmd.Parameters.AddWithValue("free", free);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                admitted.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        foreach (var (id, step) in admitted)
        {
            await ExecuteAsync(conn, tx, "INSERT INTO step_runs (task_id, step, status) VALUES (@task, @step, 'queued')",
                ("task", id), ("step", step));
            await EventAsync(conn, tx, id, "admitted", Enum.Parse<Step>(step), null, null);
        }
    }

    private static Task<int> UpdateTaskAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long id, string status,
        string? nextStep, string? waitingKind, string? stopReason, TaskState s) =>
        ExecuteAsync(conn, tx,
            """
            UPDATE tasks SET status = @status, next_step = @next, waiting_kind = @waiting, stop_reason = @reason,
                critic_round = @round, fix_count = @fixes, in_fix = @infix, updated_at = clock_timestamp()
            WHERE id = @id
            """,
            ("status", status), ("next", (object?)nextStep ?? DBNull.Value), ("waiting", (object?)waitingKind ?? DBNull.Value),
            ("reason", (object?)stopReason ?? DBNull.Value), ("round", s.CriticRound), ("fixes", s.FixCount),
            ("infix", s.InFix), ("id", id));

    private async Task MarkExecutionAsync(long executionId, string outcome)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE step_executions SET finished_at = clock_timestamp(), outcome = @outcome WHERE id = @id");
        cmd.Parameters.AddWithValue("outcome", outcome);
        cmd.Parameters.AddWithValue("id", executionId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<int> EventAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long taskId, string kind, Step? step,
        string? detail, string? worker) =>
        ExecuteAsync(conn, tx,
            "INSERT INTO task_events (task_id, kind, step, detail, worker) VALUES (@task, @kind, @step, @detail, @worker)",
            ("task", taskId), ("kind", kind), ("step", (object?)step?.ToString() ?? DBNull.Value),
            ("detail", (object?)detail ?? DBNull.Value), ("worker", (object?)worker ?? DBNull.Value));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T?> ScalarAsync<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }
}
