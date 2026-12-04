using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Risk;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public sealed record TaskFilter(long? ProjectId = null, IReadOnlyCollection<FactoryTaskStatus>? Statuses = null);

public sealed record Page<T>(IReadOnlyList<T> Items, long Total);

/// <summary>
/// Tasks and their event journal. State transitions (step results, admission, human actions) belong to the
/// Orchestrator (T-005) and are written together with their events in one transaction.
/// </summary>
public sealed class TaskRepository(NpgsqlDataSource dataSource)
{
    internal const string Columns =
        """
        id, project_id, source, external_ref, title, description, status, next_step, waiting_kind, waiting::text,
        waiting_since, pause_requested, critic_round, fix_count, in_fix, profile_version, branch, base_commit,
        outcome, stop_reason, pr_url, created_at, updated_at, finished_at, stop_code, chosen_round, reset_to,
        branch_request, pushed_commit, replanned, risk_level, risk::text
        """;

    /// <summary>
    /// Creates a queued task and its <c>created</c> event. A task from a tracker that already exists (same project,
    /// source and external reference, e.g. a repeated webhook) is returned as is with <c>Created = false</c>. A Jira
    /// issue whose task stopped or was cancelled gets a new task: a new attempt (T-013).
    /// </summary>
    public async Task<(FactoryTask Task, bool Created)> AddAsync(NewTask task, CancellationToken cancellationToken = default)
    {
        if ((task.Source == TaskSource.Manual) != (task.ExternalRef is null))
        {
            throw new ArgumentException("Manual tasks have no external reference; tracker tasks must have one.", nameof(task));
        }

        if (task.Branch is not null && task.Source != TaskSource.Manual)
        {
            throw new ArgumentException("Only a manual task names its branch; a tracker task's comes from the profile.", nameof(task));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        FactoryTask? created = null;
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO tasks (project_id, source, external_ref, title, description, status, branch_request)
            VALUES (@project_id, @source, @external_ref, @title, @description, 'queued', @branch_request)
            ON CONFLICT (project_id, source, external_ref)
                WHERE external_ref IS NOT NULL AND status NOT IN ('stopped', 'cancelled') DO NOTHING
            RETURNING {Columns}
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("project_id", task.ProjectId);
            insert.Parameters.AddWithValue("source", DbValues.TaskSource.ToDb(task.Source));
            insert.Parameters.AddWithValue("external_ref", (object?)task.ExternalRef ?? DBNull.Value);
            insert.Parameters.AddWithValue("title", task.Title);
            insert.Parameters.AddWithValue("description", task.Description);
            insert.Parameters.AddWithValue("branch_request", (object?)task.Branch ?? DBNull.Value);

            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                created = Read(reader);
            }
        }

        if (created is null)
        {
            // Read on the same connection: renting a second one here could starve a small pool.
            await transaction.RollbackAsync(cancellationToken);
            var existing = await SelectByExternalRefAsync(connection, task.ProjectId, task.Source, task.ExternalRef!, cancellationToken)
                ?? throw new InvalidOperationException("Task conflicted on its external reference but was not found.");
            return (existing, false);
        }

        var actor = task.Source == TaskSource.Manual ? EventActor.Human : EventActor.System;
        // The person who created a manual task, under the key a human action's event names its actor with.
        var detail = task.CreatedBy is null ? null : new JsonObject { ["actor"] = task.CreatedBy }.ToJsonString();
        await InsertEventAsync(connection, transaction, created.Id, "created", actor, null, detail, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return (created, true);
    }

    /// <summary>
    /// Stores the task's branch and base commit the first time its worktree is created and returns what is stored:
    /// neither changes afterwards (Stryker's <c>--since</c>, the PR diff and the PR itself depend on them). Returns null
    /// when another task of the project holds <paramref name="branch"/> already: the caller tries the next name.
    /// </summary>
    public async Task<(string Branch, string BaseCommit)?> SetWorkspaceAsync(
        long taskId, string branch, string baseCommit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE tasks
            SET branch = CASE WHEN base_commit IS NULL THEN @branch ELSE branch END,
                base_commit = coalesce(base_commit, @base_commit),
                updated_at = CASE WHEN base_commit IS NULL THEN now() ELSE updated_at END
            WHERE id = @id
            RETURNING branch, base_commit
            """);
        command.Parameters.AddWithValue("id", taskId);
        command.Parameters.AddWithValue("branch", branch);
        command.Parameters.AddWithValue("base_commit", baseCommit);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? (reader.GetString(0), reader.GetString(1))
                : throw new InvalidOperationException($"Task {taskId} does not exist.");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation && e.ConstraintName == "tasks_branch_key")
        {
            return null;
        }
    }

    /// <summary>The branches the project's tasks other than <paramref name="exceptTaskId"/> have.</summary>
    public async Task<IReadOnlyList<string>> ListBranchesAsync(long projectId, long exceptTaskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT branch FROM tasks WHERE project_id = @project AND branch IS NOT NULL AND id <> @task");
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("task", exceptTaskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var branches = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            branches.Add(reader.GetString(0));
        }

        return branches;
    }

    /// <summary>
    /// Whether an unfinished task of the project has the branch or asked for it: a new manual task cannot ask for it
    /// then. A finished task's branch can be asked for again; the new task gets it with a suffix.
    /// </summary>
    public async Task<bool> BranchInUseAsync(long projectId, string branch, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM tasks
                WHERE project_id = @project AND (branch = @branch OR branch_request = @branch)
                  AND status NOT IN ('done', 'stopped', 'cancelled'))
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("branch", branch);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Records a risk assessment of the task's change (T-041) in the transaction of the step that made it, before the
    /// route decides: <paramref name="update"/> turns the stored assessment (null at first) into the new one. A level
    /// that changes is written to the journal.
    /// </summary>
    public static async Task SaveRiskAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long? stepRunId,
        Func<RiskAssessment?, RiskAssessment> update, CancellationToken cancellationToken)
    {
        string? stored;
        await using (var read = new NpgsqlCommand("SELECT risk::text FROM tasks WHERE id = @id FOR UPDATE", connection, transaction))
        {
            read.Parameters.AddWithValue("id", taskId);
            stored = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        var earlier = RiskAssessment.FromJson(stored);
        var next = update(earlier);
        await using (var write = new NpgsqlCommand("UPDATE tasks SET risk_level = @level, risk = @risk WHERE id = @id", connection, transaction))
        {
            write.Parameters.AddWithValue("id", taskId);
            write.Parameters.AddWithValue("level", DbValues.RiskLevel.ToDb(next.Level));
            write.Parameters.Add(new NpgsqlParameter("risk", NpgsqlDbType.Jsonb) { Value = next.ToJson() });
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        if (earlier?.Level != next.Level)
        {
            await InsertEventAsync(connection, transaction, taskId, "risk_assessed", EventActor.Worker, stepRunId, new JsonObject
            {
                ["level"] = DbValues.RiskLevel.ToDb(next.Level),
                ["size"] = RiskAssessment.ToKey(next.Size),
                ["reasons"] = new JsonArray([.. next.Reasons.Select(r => r.Code).Distinct(StringComparer.Ordinal).Select(c => (JsonNode)c)]),
            }.ToJsonString(), cancellationToken);
        }
    }

    /// <summary>Records the commit the factory pushed to the task branch; the next push expects the remote to have it.</summary>
    public async Task SetPushedAsync(long taskId, string commit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("UPDATE tasks SET pushed_commit = @commit WHERE id = @id");
        command.Parameters.AddWithValue("id", taskId);
        command.Parameters.AddWithValue("commit", commit);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The worktree reached the commit it had to move to; a newer request (another one set meanwhile) stays.</summary>
    public async Task ClearResetAsync(long taskId, string commit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("UPDATE tasks SET reset_to = NULL WHERE id = @id AND reset_to = @commit");
        command.Parameters.AddWithValue("id", taskId);
        command.Parameters.AddWithValue("commit", commit);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Statuses of the given tasks; ids that do not exist are left out.</summary>
    public async Task<IReadOnlyDictionary<long, FactoryTaskStatus>> GetStatusesAsync(
        IReadOnlyCollection<long> ids, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT id, status FROM tasks WHERE id = ANY(@ids)");
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var statuses = new Dictionary<long, FactoryTaskStatus>();
        while (await reader.ReadAsync(cancellationToken))
        {
            statuses[reader.GetInt64(0)] = DbValues.TaskStatus.FromDb(reader.GetString(1));
        }

        return statuses;
    }

    public async Task<FactoryTask?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM tasks WHERE id = @id");
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The newest task of an issue: an issue may have earlier attempts that failed (T-012, T-013).</summary>
    public async Task<FactoryTask?> FindByExternalRefAsync(
        long projectId,
        TaskSource source,
        string externalRef,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await SelectByExternalRefAsync(connection, projectId, source, externalRef, cancellationToken);
    }

    private static async Task<FactoryTask?> SelectByExternalRefAsync(
        NpgsqlConnection connection,
        long projectId,
        TaskSource source,
        string externalRef,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM tasks
            WHERE project_id = @project_id AND source = @source AND external_ref = @external_ref
            ORDER BY id DESC LIMIT 1
            """,
            connection);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("source", DbValues.TaskSource.ToDb(source));
        command.Parameters.AddWithValue("external_ref", externalRef);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Newest first, as the dashboard and project lists show tasks.</summary>
    public async Task<Page<FactoryTask>> ListAsync(
        TaskFilter filter,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        const string where =
            """
            WHERE (@project_id::bigint IS NULL OR project_id = @project_id)
              AND (@statuses::text[] IS NULL OR status = ANY(@statuses))
              AND project_id IN (SELECT id FROM projects WHERE eval_run_id IS NULL)
            """;

        // REPEATABLE READ gives both statements one snapshot, so the page and the total agree.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand($"SELECT {Columns} FROM tasks {where} ORDER BY created_at DESC, id DESC OFFSET @offset LIMIT @limit"),
                new NpgsqlBatchCommand($"SELECT count(*) FROM tasks {where}"),
            },
        };

        foreach (NpgsqlBatchCommand command in batch.BatchCommands)
        {
            command.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Bigint) { Value = (object?)filter.ProjectId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("statuses", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = filter.Statuses is null ? DBNull.Value : filter.Statuses.Select(DbValues.TaskStatus.ToDb).ToArray(),
            });
            command.Parameters.AddWithValue("offset", offset);
            command.Parameters.AddWithValue("limit", limit);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var items = new List<FactoryTask>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(Read(reader));
        }

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new Page<FactoryTask>(items, reader.GetInt64(0));
    }

    /// <summary>
    /// Finished tasks whose pull request is open (outcome <c>pr_open</c>), with the result of their Publish PR step:
    /// what the pull request watcher follows until it is merged.
    /// </summary>
    public async Task<IReadOnlyList<(FactoryTask Task, string? PublishJson)>> ListOpenPullRequestsAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {Columns},
                   (SELECT s.result::text FROM step_runs s
                    WHERE s.task_id = t.id AND s.kind = 'publish' AND s.status = 'succeeded' ORDER BY s.id DESC LIMIT 1)
            FROM tasks t
            WHERE t.status = 'done' AND t.outcome = 'pr_open' AND t.pr_url IS NOT NULL
              -- A local pull request (eval runs) is never reviewed or merged.
              AND t.project_id IN (SELECT id FROM projects WHERE scm <> 'local')
            ORDER BY t.id
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<(FactoryTask, string?)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var publish = reader.IsDBNull(reader.FieldCount - 1) ? null : reader.GetString(reader.FieldCount - 1);
            result.Add((Read(reader), publish));
        }

        return result;
    }

    /// <summary>The pull request of a finished task was merged: its outcome becomes <c>merged</c>, once.</summary>
    public async Task<bool> MarkMergedAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(
            "UPDATE tasks SET outcome = 'merged', updated_at = now() WHERE id = @id AND outcome = 'pr_open'", connection, transaction))
        {
            command.Parameters.AddWithValue("id", taskId);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await InsertEventAsync(connection, transaction, taskId, "pr_merged", EventActor.System, null, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<TaskEvent> AppendEventAsync(
        long taskId,
        string kind,
        EventActor actor,
        long? stepRunId = null,
        string? detailJson = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var appended = await InsertEventAsync(connection, transaction, taskId, kind, actor, stepRunId, detailJson, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return appended;
    }

    public async Task<IReadOnlyList<TaskEvent>> ListEventsAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, task_id, at, kind, actor, step_run_id, detail::text FROM task_events WHERE task_id = @task_id ORDER BY id");
        command.Parameters.AddWithValue("task_id", taskId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<TaskEvent>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadEvent(reader));
        }

        return result;
    }

    /// <summary>Channel of <c>pg_notify</c> sent for every event: <c>{"task_id", "event_id", "kind"}</c>.</summary>
    public const string EventsChannel = "task_events";

    /// <summary>
    /// Appends an event inside the caller's transaction. Takes the task row lock first, so events of one task get ids
    /// in commit order; a transition that already holds the lock (FOR UPDATE) just keeps it.
    /// </summary>
    internal static async Task<TaskEvent> InsertEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long taskId,
        string kind,
        EventActor actor,
        long? stepRunId,
        string? detailJson,
        CancellationToken cancellationToken)
    {
        await using (var lockTask = new NpgsqlCommand("SELECT 1 FROM tasks WHERE id = @task_id FOR UPDATE", connection, transaction))
        {
            lockTask.Parameters.AddWithValue("task_id", taskId);
            if (await lockTask.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Task {taskId} does not exist.");
            }
        }

        // pg_notify is delivered on commit: listeners (live updates for the UI) hear only committed transitions.
        await using var insert = new NpgsqlCommand(
            """
            WITH inserted AS (
                INSERT INTO task_events (task_id, kind, actor, step_run_id, detail)
                VALUES (@task_id, @kind, @actor, @step_run_id, @detail)
                RETURNING id, task_id, at, kind, actor, step_run_id, detail
            )
            SELECT id, task_id, at, kind, actor, step_run_id, detail::text,
                   pg_notify('task_events', json_build_object('task_id', task_id, 'event_id', id, 'kind', kind)::text)
            FROM inserted
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("task_id", taskId);
        insert.Parameters.AddWithValue("kind", kind);
        insert.Parameters.AddWithValue("actor", DbValues.EventActor.ToDb(actor));
        insert.Parameters.Add(new NpgsqlParameter("step_run_id", NpgsqlDbType.Bigint) { Value = (object?)stepRunId ?? DBNull.Value });
        insert.Parameters.Add(new NpgsqlParameter("detail", NpgsqlDbType.Jsonb) { Value = (object?)detailJson ?? DBNull.Value });

        await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadEvent(reader);
    }

    internal static TaskEvent ReadEvent(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        reader.GetString(3),
        DbValues.EventActor.FromDb(reader.GetString(4)),
        reader.IsDBNull(5) ? null : reader.GetInt64(5),
        reader.IsDBNull(6) ? null : reader.GetString(6));

    internal static FactoryTask Read(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        ProjectId = reader.GetInt64(1),
        Source = DbValues.TaskSource.FromDb(reader.GetString(2)),
        ExternalRef = reader.IsDBNull(3) ? null : reader.GetString(3),
        Title = reader.GetString(4),
        Description = reader.GetString(5),
        Status = DbValues.TaskStatus.FromDb(reader.GetString(6)),
        NextStep = reader.IsDBNull(7) ? null : reader.GetString(7),
        WaitingKind = reader.IsDBNull(8) ? null : DbValues.WaitingKind.FromDb(reader.GetString(8)),
        WaitingJson = reader.IsDBNull(9) ? null : reader.GetString(9),
        WaitingSince = reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        PauseRequested = reader.GetBoolean(11),
        CriticRound = reader.GetInt32(12),
        FixCount = reader.GetInt32(13),
        InFix = reader.GetBoolean(14),
        ProfileVersion = reader.IsDBNull(15) ? null : reader.GetInt32(15),
        Branch = reader.IsDBNull(16) ? null : reader.GetString(16),
        BaseCommit = reader.IsDBNull(17) ? null : reader.GetString(17),
        Outcome = reader.IsDBNull(18) ? null : DbValues.TaskOutcome.FromDb(reader.GetString(18)),
        StopReason = reader.IsDBNull(19) ? null : reader.GetString(19),
        PrUrl = reader.IsDBNull(20) ? null : reader.GetString(20),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(21),
        UpdatedAt = reader.GetFieldValue<DateTimeOffset>(22),
        FinishedAt = reader.IsDBNull(23) ? null : reader.GetFieldValue<DateTimeOffset>(23),
        StopCode = reader.IsDBNull(24) ? null : DbValues.StopCode.FromDb(reader.GetString(24)),
        ChosenRound = reader.IsDBNull(25) ? null : reader.GetInt32(25),
        ResetTo = reader.IsDBNull(26) ? null : reader.GetString(26),
        BranchRequest = reader.IsDBNull(27) ? null : reader.GetString(27),
        PushedCommit = reader.IsDBNull(28) ? null : reader.GetString(28),
        Replanned = reader.GetBoolean(29),
        RiskLevel = reader.IsDBNull(30) ? null : DbValues.RiskLevel.FromDb(reader.GetString(30)),
        RiskJson = reader.IsDBNull(31) ? null : reader.GetString(31),
    };
}
