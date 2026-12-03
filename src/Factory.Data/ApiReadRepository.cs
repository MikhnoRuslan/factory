using Npgsql;

namespace Factory.Data;

/// <summary>Reads the Factory API needs on top of the step queue (T-021): tokens per step, log batches, active tasks, slots.</summary>
public sealed class ApiReadRepository(NpgsqlDataSource dataSource)
{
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
