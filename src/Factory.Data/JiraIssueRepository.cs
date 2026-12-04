using Factory.Domain;
using Npgsql;

namespace Factory.Data;

/// <summary>What the issue of a Jira task last showed of it (T-013): state, result label, the factory's comment.</summary>
/// <param name="TaskUpdatedAt">The task's <c>updated_at</c> when the issue was brought up to date.</param>
public sealed record JiraIssueState(string State, string? Label, long? CommentId, DateTimeOffset TaskUpdatedAt);

/// <summary>
/// The Jira intake's record of each task's issue (T-013), so a pass touches Jira only for tasks that changed since the
/// issue was last brought up to date.
/// </summary>
public sealed class JiraIssueRepository(NpgsqlDataSource dataSource)
{
    /// <summary>
    /// The project's Jira tasks whose issue was never brought up to date or that changed since, oldest first, with
    /// what the issue shows now. Only the newest attempt of an issue: an earlier one that failed must not show over it.
    /// </summary>
    public async Task<IReadOnlyList<(FactoryTask Task, JiraIssueState? Shown)>> ListChangedAsync(
        long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {TaskRepository.Columns}, j.state, j.label, j.comment_id, j.task_updated_at
            FROM tasks t LEFT JOIN jira_issues j ON j.task_id = t.id
            WHERE t.project_id = @project_id AND t.source = 'jira'
              AND (j.task_id IS NULL OR t.updated_at > j.task_updated_at)
              AND NOT EXISTS (SELECT 1 FROM tasks n
                              WHERE n.project_id = t.project_id AND n.source = 'jira' AND n.external_ref = t.external_ref AND n.id > t.id)
            ORDER BY t.id
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<(FactoryTask, JiraIssueState?)>();
        var first = reader.FieldCount - 4;
        while (await reader.ReadAsync(cancellationToken))
        {
            var shown = reader.IsDBNull(first) ? null : new JiraIssueState(
                reader.GetString(first),
                reader.IsDBNull(first + 1) ? null : reader.GetString(first + 1),
                reader.IsDBNull(first + 2) ? null : reader.GetInt64(first + 2),
                reader.GetFieldValue<DateTimeOffset>(first + 3));
            result.Add((TaskRepository.Read(reader), shown));
        }

        return result;
    }

    public async Task<JiraIssueState?> GetAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT state, label, comment_id, task_updated_at FROM jira_issues WHERE task_id = @task_id");
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new JiraIssueState(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }

    public async Task SaveAsync(long taskId, JiraIssueState state, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO jira_issues (task_id, state, label, comment_id, task_updated_at)
            VALUES (@task_id, @state, @label, @comment_id, @task_updated_at)
            ON CONFLICT (task_id) DO UPDATE
            SET state = excluded.state, label = excluded.label, comment_id = excluded.comment_id, task_updated_at = excluded.task_updated_at
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("state", state.State);
        command.Parameters.AddWithValue("label", (object?)state.Label ?? DBNull.Value);
        command.Parameters.AddWithValue("comment_id", (object?)state.CommentId ?? DBNull.Value);
        command.Parameters.AddWithValue("task_updated_at", state.TaskUpdatedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The issue's summary and description replace the task's while it waits for a human: a person who splits or
    /// rewrites the issue before handing it back changes what the next attempt works on. Recorded in the journal.
    /// </summary>
    public async Task<bool> UpdateTaskTextAsync(long taskId, string title, string description, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE tasks SET title = @title, description = @description, updated_at = now()
            WHERE id = @id AND status = 'waiting_human' AND (title <> @title OR description <> @description)
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("id", taskId);
            update.Parameters.AddWithValue("title", title);
            update.Parameters.AddWithValue("description", description);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await TaskRepository.InsertEventAsync(connection, transaction, taskId, "text_updated", EventActor.System, null,
            """{"from":"jira"}""", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
