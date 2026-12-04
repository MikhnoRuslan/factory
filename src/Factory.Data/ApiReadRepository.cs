using Factory.Domain;
using Factory.Domain.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>Reads the Factory API needs on top of the step queue (T-021): tokens per step, log batches, active tasks, slots.</summary>
public sealed class ApiReadRepository(NpgsqlDataSource dataSource)
{
    /// <summary>
    /// The review history of the tasks created since <paramref name="since"/>, of one project or all (T-038): their
    /// STOPs, returns to Planning and STOP decisions, and their succeeded critic runs. Without a project, the hidden
    /// projects of eval runs are left out. Both reads see one snapshot: a step's verdict and the STOP it caused come
    /// together or not at all.
    /// </summary>
    public async Task<ReviewStats> ReviewStatsAsync(long? projectId, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        const string Tasks = """
            SELECT id FROM tasks WHERE created_at >= @since
              AND (project_id = @project_id OR (@project_id IS NULL AND project_id IN (SELECT id FROM projects WHERE eval_run_id IS NULL)))
            """;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var events = new List<TaskEvent>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT id, task_id, at, kind, actor, step_run_id, detail::text FROM task_events
            WHERE task_id IN ({Tasks}) AND kind IN ('stopped', 'replanned', 'resolve_stop')
            ORDER BY id
            """, connection, transaction))
        {
            AddWindow(command, projectId, since);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(TaskRepository.ReadEvent(reader));
            }
        }

        var critics = new List<StepRun>();
        await using (var command = new NpgsqlCommand(
            $"""
            SELECT id, task_id, name, executor, round, fix, attempt, verdict, result::text, created_at FROM step_runs
            WHERE task_id IN ({Tasks}) AND kind = 'critic' AND status = 'succeeded'
            ORDER BY id
            """, connection, transaction))
        {
            AddWindow(command, projectId, since);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                critics.Add(new StepRun
                {
                    Id = reader.GetInt64(0),
                    TaskId = reader.GetInt64(1),
                    Step = StepRef.Critic,
                    Name = reader.GetString(2),
                    Executor = DbValues.Executor.FromDb(reader.GetString(3)),
                    Status = StepRunStatus.Succeeded,
                    Round = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    Fix = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    Attempt = reader.GetInt32(6),
                    Verdict = reader.IsDBNull(7) ? null : reader.GetString(7),
                    ResultJson = reader.IsDBNull(8) ? null : reader.GetString(8),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(9),
                });
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return ReviewMetrics.Compute(events, critics);
    }

    private static void AddWindow(NpgsqlCommand command, long? projectId, DateTimeOffset since)
    {
        command.Parameters.AddWithValue("since", since);
        command.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Bigint) { Value = (object?)projectId ?? DBNull.Value });
    }

    /// <summary>All tokens (input, cache, output) each step run of a task used, over all its executions.</summary>
    public async Task<IReadOnlyDictionary<long, long>> StepTokensAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT e.step_run_id, sum(u.input_tokens + u.cache_read_tokens + u.cache_write_tokens + u.output_tokens)::bigint
            FROM token_usage u JOIN step_executions e ON e.id = u.step_execution_id
            WHERE u.task_id = @task_id
            GROUP BY e.step_run_id
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tokens = new Dictionary<long, long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            tokens[reader.GetInt64(0)] = reader.GetInt64(1);
        }

        return tokens;
    }

    /// <summary>The version of the project's stored files each step of a task worked with (T-036); steps on the repository's files are left out.</summary>
    public async Task<IReadOnlyDictionary<long, int>> StepFilesVersionsAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, files_version FROM step_runs WHERE task_id = @task_id AND files_version IS NOT NULL");
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new Dictionary<long, int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            versions[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        return versions;
    }

    /// <summary>
    /// The log lines of one written batch (its <c>agent_logs</c> notification names the id range). Batches of one task
    /// written at once can commit out of id order, so the live stream reads each batch by its own range.
    /// </summary>
    public async Task<IReadOnlyList<AgentLogEntry>> LogBatchAsync(long taskId, long firstId, long lastId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, task_id, step_run_id, at, kind, text FROM agent_logs
            WHERE task_id = @task_id AND id BETWEEN @first AND @last ORDER BY id
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("first", firstId);
        command.Parameters.AddWithValue("last", lastId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<AgentLogEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new AgentLogEntry(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetFieldValue<DateTimeOffset>(3),
                Enum.Parse<AgentLogKind>(reader.GetString(4), ignoreCase: true), reader.GetString(5)));
        }

        return lines;
    }

    /// <summary>Tasks that are not finished: after a lost live connection the UI is told to refetch them.</summary>
    public async Task<IReadOnlyList<long>> ActiveTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id FROM tasks WHERE status IN ('queued', 'running', 'waiting_human', 'paused') ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    /// <summary>Running tasks per project: the slots taken against the profile's <c>tasks.max_parallel</c>.</summary>
    public async Task<IReadOnlyDictionary<long, int>> RunningPerProjectAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT project_id, count(*)::int FROM tasks WHERE status = 'running' GROUP BY project_id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var running = new Dictionary<long, int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            running[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        return running;
    }
}
