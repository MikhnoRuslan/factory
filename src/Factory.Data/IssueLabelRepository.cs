using Factory.Domain;
using Npgsql;

namespace Factory.Data;

/// <summary>What the issue of a tracker task last showed of it: the state and the result label.</summary>
/// <param name="State">Which label the issue shows: <c>running</c>, <c>question</c>, <c>blocked</c>, <c>failed</c>, <c>done</c> or <c>cancelled</c>.</param>
/// <param name="Label">The result label the factory left on the issue; null when it left none.</param>
/// <param name="TaskUpdatedAt">The task's <c>updated_at</c> when the issue was brought up to date.</param>
public sealed record IssueLabelState(string State, string? Label, DateTimeOffset TaskUpdatedAt);

/// <summary>
/// The intakes' record of each task's issue, Jira and GitHub alike (T-012, T-013), so a pass touches the tracker only
/// for tasks that changed since the issue was last brought up to date.
/// </summary>
public sealed class IssueLabelRepository(NpgsqlDataSource dataSource)
{
    /// <summary>
    /// The project's tasks of <paramref name="source"/> whose issue was never brought up to date or that changed since,
    /// oldest first, with what the issue shows now. Only the newest attempt of an issue: an earlier one that failed must
    /// not show over it.
    /// </summary>
    public async Task<IReadOnlyList<(FactoryTask Task, IssueLabelState? Shown)>> ListChangedAsync(
        long projectId, TaskSource source, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {TaskRepository.Columns}, l.state, l.label, l.task_updated_at
            FROM tasks t LEFT JOIN issue_labels l ON l.task_id = t.id
            WHERE t.project_id = @project_id AND t.source = @source
              AND (l.task_id IS NULL OR t.updated_at > l.task_updated_at)
              AND NOT EXISTS (SELECT 1 FROM tasks n
                              WHERE n.project_id = t.project_id AND n.source = t.source AND n.external_ref = t.external_ref AND n.id > t.id)
            ORDER BY t.id
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("source", DbValues.TaskSource.ToDb(source));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<(FactoryTask, IssueLabelState?)>();
        var first = reader.FieldCount - 3;
        while (await reader.ReadAsync(cancellationToken))
        {
            var shown = reader.IsDBNull(first) ? null : new IssueLabelState(
                reader.GetString(first),
                reader.IsDBNull(first + 1) ? null : reader.GetString(first + 1),
                reader.GetFieldValue<DateTimeOffset>(first + 2));
            result.Add((TaskRepository.Read(reader), shown));
        }

        return result;
    }

    public async Task<IssueLabelState?> GetAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT state, label, task_updated_at FROM issue_labels WHERE task_id = @task_id");
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new IssueLabelState(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2))
            : null;
    }

    public async Task SaveAsync(long taskId, IssueLabelState state, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO issue_labels (task_id, state, label, task_updated_at)
            VALUES (@task_id, @state, @label, @task_updated_at)
            ON CONFLICT (task_id) DO UPDATE
            SET state = excluded.state, label = excluded.label, task_updated_at = excluded.task_updated_at
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("state", state.State);
        command.Parameters.AddWithValue("label", (object?)state.Label ?? DBNull.Value);
        command.Parameters.AddWithValue("task_updated_at", state.TaskUpdatedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
