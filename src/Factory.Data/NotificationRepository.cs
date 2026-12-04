using Factory.Domain;
using Factory.Domain.Notifications;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>An address a project's mail goes to, with who added it and when.</summary>
public sealed record StoredRecipient(string Address, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>A set of addresses refused as a whole: <see cref="Code"/> is the error code, <see cref="Address"/> the address.</summary>
public sealed class RecipientsRejectedException(string code, string? address) : Exception($"{code}: {address}")
{
    public string Code { get; } = code;

    public string? Address { get; } = address;
}

/// <summary>
/// A mail to send about a waiting task, with the task as it is when the worker claims it. <see cref="StillWaiting"/>
/// is false when the episode the mail is about is over: the task no longer waits for that, or waits again since.
/// </summary>
/// <param name="Attempts">Send attempts made before this one.</param>
/// <param name="Author">The sign-in name of the person who created a manual task (<c>local</c> without sign-in).</param>
public sealed record PendingNotification(
    long Id,
    long TaskId,
    WaitingKind Kind,
    int Attempts,
    long ProjectId,
    string ProjectName,
    string TaskTitle,
    TaskSource Source,
    string? ExternalRef,
    bool StillWaiting,
    string? StopReason,
    string? PrUrl,
    string? WaitingJson,
    string? Author);

/// <summary>A mail as the settings screen lists it.</summary>
public sealed record NotificationRecord(
    long Id,
    long TaskId,
    string TaskTitle,
    WaitingKind Kind,
    NotificationStatus Status,
    NotificationSkip? Skip,
    int Attempts,
    IReadOnlyList<string> Recipients,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

/// <summary>
/// Mail about tasks waiting for a human (T-014): the outbox the task transitions fill and the notification worker
/// empties, and each project's recipients.
/// </summary>
public sealed class NotificationRepository(NpgsqlDataSource dataSource)
{
    /// <summary>The longest error text kept for a failed attempt.</summary>
    public const int MaxErrorLength = 2000;

    /// <summary>
    /// Queues the mail about the waiting episode that <paramref name="eventId"/> (the task's <c>waiting_human</c> or
    /// <c>stopped</c> event) starts, inside the transition's transaction. Tasks of eval runs get none: nobody reads them.
    /// </summary>
    internal static async Task EnqueueAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long eventId, WaitingKind kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO notifications (task_id, event_id, waiting_kind)
            SELECT t.id, @event_id, @kind
            FROM tasks t JOIN projects p ON p.id = t.project_id
            WHERE t.id = @task_id AND p.eval_run_id IS NULL
            ON CONFLICT (event_id) DO NOTHING
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("event_id", eventId);
        command.Parameters.AddWithValue("kind", DbValues.WaitingKind.ToDb(kind));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredRecipient>> RecipientsAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT address, updated_at, updated_by FROM project_notification_recipients WHERE project_id = @project ORDER BY lower(address)");
        command.Parameters.AddWithValue("project", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<StoredRecipient>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new StoredRecipient(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2)));
        }

        return result;
    }

    /// <summary>
    /// Replaces the project's recipients with <paramref name="addresses"/> and returns them as stored; an address that
    /// stays keeps who added it. Throws <see cref="RecipientsRejectedException"/> when the list is not valid.
    /// </summary>
    public async Task<IReadOnlyList<StoredRecipient>> SaveRecipientsAsync(
        long projectId, IReadOnlyList<string> addresses, string actor, CancellationToken cancellationToken = default)
    {
        var (normalized, error) = NotificationRecipients.Normalize(addresses);
        if (error is { } problem)
        {
            throw new RecipientsRejectedException(problem.Code, problem.Address);
        }

        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            // The project's row is the lock: two saves never mix.
            await using (var lockProject = new NpgsqlCommand("SELECT 1 FROM projects WHERE id = @project FOR UPDATE", connection, transaction))
            {
                lockProject.Parameters.AddWithValue("project", projectId);
                if (await lockProject.ExecuteScalarAsync(cancellationToken) is null)
                {
                    throw new InvalidOperationException($"Project {projectId} does not exist.");
                }
            }

            var list = new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = normalized.ToArray() };
            await using (var delete = new NpgsqlCommand(
                "DELETE FROM project_notification_recipients WHERE project_id = @project AND address <> ALL(@addresses)", connection, transaction))
            {
                delete.Parameters.AddWithValue("project", projectId);
                delete.Parameters.Add(list.Clone());
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO project_notification_recipients (project_id, address, updated_by)
                SELECT @project, a, @actor FROM unnest(@addresses) AS a
                ON CONFLICT DO NOTHING
                """,
                connection,
                transaction))
            {
                insert.Parameters.AddWithValue("project", projectId);
                insert.Parameters.Add(list.Clone());
                insert.Parameters.AddWithValue("actor", actor);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return await RecipientsAsync(projectId, cancellationToken);
    }

    /// <summary>
    /// Claims up to <paramref name="limit"/> mails that are due and pushes their next attempt <paramref name="lease"/>
    /// ahead: a worker that dies while sending leaves them to be tried again then.
    /// </summary>
    public async Task<IReadOnlyList<PendingNotification>> ClaimAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH due AS (
                SELECT id FROM notifications
                WHERE status = 'pending' AND next_attempt_at <= now()
                ORDER BY next_attempt_at, id
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            ), claimed AS (
                UPDATE notifications n SET next_attempt_at = now() + @lease
                FROM due WHERE n.id = due.id
                RETURNING n.id, n.task_id, n.waiting_kind, n.attempts
            )
            SELECT c.id, c.task_id, c.waiting_kind, c.attempts, t.project_id, p.name, t.title, t.source, t.external_ref,
                   t.status = 'waiting_human' AND t.waiting_kind = c.waiting_kind
                       AND NOT EXISTS (SELECT 1 FROM notifications later WHERE later.task_id = c.task_id AND later.id > c.id),
                   t.stop_reason, t.pr_url, t.waiting::text,
                   (SELECT e.detail->>'actor' FROM task_events e WHERE e.task_id = t.id AND e.kind = 'created' ORDER BY e.id LIMIT 1)
            FROM claimed c
            JOIN tasks t ON t.id = c.task_id
            JOIN projects p ON p.id = t.project_id
            ORDER BY c.id
            """);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("lease", lease);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<PendingNotification>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PendingNotification(
                reader.GetInt64(0),
                reader.GetInt64(1),
                DbValues.WaitingKind.FromDb(reader.GetString(2)),
                reader.GetInt32(3),
                reader.GetInt64(4),
                reader.GetString(5),
                reader.GetString(6),
                DbValues.TaskSource.FromDb(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetBoolean(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return result;
    }

    public async Task MarkSentAsync(long id, IReadOnlyList<string> recipients, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE notifications SET status = 'sent', attempts = attempts + 1, recipients = @recipients, last_error = NULL,
                                     finished_at = now()
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(new NpgsqlParameter("recipients", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = recipients.ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkSkippedAsync(long id, NotificationSkip reason, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE notifications SET status = 'skipped', skip_reason = @reason, finished_at = now() WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("reason", DbValues.NotificationSkip.ToDb(reason));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// An attempt failed: the mail is tried again after <paramref name="retryIn"/>, or, when that is null, it failed for
    /// good. The error is kept either way.
    /// </summary>
    public async Task MarkAttemptFailedAsync(
        long id, IReadOnlyList<string> recipients, string error, TimeSpan? retryIn, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE notifications SET
                attempts = attempts + 1,
                recipients = @recipients,
                last_error = @error,
                status = CASE WHEN @retry::interval IS NULL THEN 'failed' ELSE 'pending' END,
                next_attempt_at = CASE WHEN @retry::interval IS NULL THEN next_attempt_at ELSE now() + @retry::interval END,
                finished_at = CASE WHEN @retry::interval IS NULL THEN now() END
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(new NpgsqlParameter("recipients", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = recipients.ToArray() });
        command.Parameters.AddWithValue("error", error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
        command.Parameters.Add(new NpgsqlParameter("retry", NpgsqlDbType.Interval) { Value = retryIn is { } delay ? delay : DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Skips every pending mail for <paramref name="reason"/> (e-mail is off) and returns how many.</summary>
    public async Task<int> SkipPendingAsync(NotificationSkip reason, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE notifications SET status = 'skipped', skip_reason = @reason, finished_at = now() WHERE status = 'pending'");
        command.Parameters.AddWithValue("reason", DbValues.NotificationSkip.ToDb(reason));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The project's latest mails, newest first.</summary>
    public async Task<IReadOnlyList<NotificationRecord>> RecentAsync(long projectId, int limit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT n.id, n.task_id, t.title, n.waiting_kind, n.status, n.skip_reason, n.attempts, n.recipients, n.last_error,
                   n.created_at, n.finished_at
            FROM notifications n JOIN tasks t ON t.id = n.task_id
            WHERE t.project_id = @project
            ORDER BY n.id DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<NotificationRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new NotificationRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                DbValues.WaitingKind.FromDb(reader.GetString(3)),
                DbValues.NotificationStatus.FromDb(reader.GetString(4)),
                reader.IsDBNull(5) ? null : DbValues.NotificationSkip.FromDb(reader.GetString(5)),
                reader.GetInt32(6),
                reader.GetFieldValue<string[]>(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetFieldValue<DateTimeOffset>(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10)));
        }

        return result;
    }
}
