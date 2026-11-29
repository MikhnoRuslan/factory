using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data.Queue;

/// <summary>
/// Human actions as the API records them and step runs as the UI reads them. Recording an action does not change
/// the task: the Orchestrator applies it (<see cref="TaskEngine.ApplyHumanActionsAsync"/>).
/// </summary>
public sealed class HumanActionRepository(NpgsqlDataSource dataSource)
{
    private const string Columns = "id, task_id, kind, payload::text, actor, at, consumed_at, result, error";

    /// <summary>
    /// Records an action. Actions of one task are inserted under the task's row lock, so their ids follow commit order
    /// and the Orchestrator never sees a later action before an earlier one has committed.
    /// </summary>
    public async Task<HumanAction> AddAsync(
        long taskId, HumanActionKind kind, string? payloadJson, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockTask = new NpgsqlCommand("SELECT 1 FROM tasks WHERE id = @task_id FOR NO KEY UPDATE", connection, transaction))
        {
            lockTask.Parameters.AddWithValue("task_id", taskId);
            if (await lockTask.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Task {taskId} does not exist.");
            }
        }

        HumanAction added;
        await using (var command = new NpgsqlCommand(
            $"""
            INSERT INTO human_actions (task_id, kind, payload, actor) VALUES (@task_id, @kind, @payload, @actor)
            RETURNING {Columns}
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("task_id", taskId);
            command.Parameters.AddWithValue("kind", DbValues.HumanActionKind.ToDb(kind));
            command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = (object?)payloadJson ?? DBNull.Value });
            command.Parameters.AddWithValue("actor", actor);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            added = Read(reader);
        }

        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    public async Task<HumanAction?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM human_actions WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Step runs of a task in queue order, with what each reported.</summary>
    public async Task<IReadOnlyList<StepRun>> ListStepRunsAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, task_id, kind, name, executor, model, effort, status, round, fix, attempt, verdict, result::text, error,
                   created_at, started_at, finished_at
            FROM step_runs WHERE task_id = @task_id ORDER BY id
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var runs = new List<StepRun>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = DbValues.StepKind.FromDb(reader.GetString(2));
            runs.Add(new StepRun
            {
                Id = reader.GetInt64(0),
                TaskId = reader.GetInt64(1),
                Step = kind == StepKind.Custom ? StepRef.Custom(reader.GetString(3)) : StepRef.Builtin(kind),
                Name = reader.GetString(3),
                Executor = DbValues.Executor.FromDb(reader.GetString(4)),
                Model = reader.IsDBNull(5) ? null : reader.GetString(5),
                Effort = reader.IsDBNull(6) ? null : DbValues.Effort.FromDb(reader.GetString(6)),
                Status = DbValues.StepRunStatus.FromDb(reader.GetString(7)),
                Round = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                Fix = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                Attempt = reader.GetInt32(10),
                Verdict = reader.IsDBNull(11) ? null : reader.GetString(11),
                ResultJson = reader.IsDBNull(12) ? null : reader.GetString(12),
                Error = reader.IsDBNull(13) ? null : reader.GetString(13),
                CreatedAt = reader.GetFieldValue<DateTimeOffset>(14),
                StartedAt = reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
                FinishedAt = reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
            });
        }

        return runs;
    }

    private static HumanAction Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        DbValues.HumanActionKind.FromDb(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : DbValues.HumanActionResult.FromDb(reader.GetString(7)),
        reader.IsDBNull(8) ? null : reader.GetString(8));
}
