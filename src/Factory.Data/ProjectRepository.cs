using Factory.Domain;
using Npgsql;

namespace Factory.Data;

public enum ProjectDeleteOutcome
{
    Deleted,
    NotFound,
    /// <summary>Tasks of the project are queued, running, waiting for a human or paused: they are cancelled first.</summary>
    ActiveTasks,
    /// <summary>The project's readiness check runs now; it is asked for again when it was only requested.</summary>
    CheckRunning,
}

/// <param name="ActiveTasks">How many tasks keep the project from being deleted (<see cref="ProjectDeleteOutcome.ActiveTasks"/>).</param>
public sealed record ProjectDeletion(ProjectDeleteOutcome Outcome, int ActiveTasks = 0);

public sealed class ProjectRepository(NpgsqlDataSource dataSource)
{
    private const string Columns = "id, name, color, scm, repo_url, default_branch, created_at, updated_at, eval_run_id";

    /// <summary>Creates a project with its first profile version in one transaction.</summary>
    public async Task<Project> AddAsync(
        NewProject project,
        ProfileSource profileSource,
        string profileJson,
        string? repoCommit = null,
        CancellationToken cancellationToken = default) =>
        await AddAsync(project, profileSource, profileJson, repoCommit, evalRunId: null, cancellationToken);

    /// <summary>A project for one case of an eval run (T-027): left out of <see cref="ListAsync"/>.</summary>
    public async Task<Project> AddEvalAsync(
        NewProject project,
        long evalRunId,
        ProfileSource profileSource,
        string profileJson,
        string? repoCommit = null,
        CancellationToken cancellationToken = default) =>
        await AddAsync(project, profileSource, profileJson, repoCommit, evalRunId, cancellationToken);

    private async Task<Project> AddAsync(
        NewProject project,
        ProfileSource profileSource,
        string profileJson,
        string? repoCommit,
        long? evalRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Project created;
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO projects (name, color, scm, repo_url, default_branch, eval_run_id)
            VALUES (@name, @color, @scm, @repo_url, @default_branch, @eval_run_id)
            RETURNING {Columns}
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("name", project.Name);
            insert.Parameters.AddWithValue("color", project.Color);
            insert.Parameters.AddWithValue("scm", DbValues.Scm.ToDb(project.Scm));
            insert.Parameters.AddWithValue("repo_url", project.RepoUrl);
            insert.Parameters.AddWithValue("default_branch", project.DefaultBranch);
            insert.Parameters.Add(new NpgsqlParameter("eval_run_id", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)evalRunId ?? DBNull.Value });

            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            created = Read(reader);
        }

        await ProfileRepository.InsertVersionAsync(
            connection, transaction, created.Id, 1, profileSource, profileJson, repoCommit, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<Project?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM projects WHERE id = @id");
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The user's projects; the throw-away projects of eval runs are left out.</summary>
    public async Task<IReadOnlyList<Project>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM projects WHERE eval_run_id IS NULL ORDER BY name");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var result = new List<Project>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    /// <summary>
    /// Deletes the project and everything the factory keeps about it in its database: profile versions, tasks with their
    /// steps, logs, reports and token usage, memory, stored files, the readiness check. The repository is not touched.
    /// Refused while a task of the project is not finished or its readiness check runs. Eval projects are not deleted here.
    /// </summary>
    public async Task<ProjectDeletion> DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The locked row keeps a new task out until the delete is committed: inserting one needs the row for its foreign
        // key, so it waits and then fails. The locked check is skipped by the readiness worker, which claims with SKIP LOCKED.
        async Task<object?> ScalarAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            return await command.ExecuteScalarAsync(cancellationToken);
        }

        // Memory writers take the project's memory lock before they lock their rows: so does the delete, or the curator
        // (a candidate locked, waiting for the project row) and the delete (the row locked, waiting for the candidate) deadlock.
        await using (var memoryLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@space, @id::int)", connection, transaction))
        {
            memoryLock.Parameters.AddWithValue("space", MemoryRepository.LockSpace);
            memoryLock.Parameters.AddWithValue("id", id);
            await memoryLock.ExecuteNonQueryAsync(cancellationToken);
        }

        if (await ScalarAsync("SELECT id FROM projects WHERE id = @id AND eval_run_id IS NULL FOR UPDATE") is null)
        {
            return new ProjectDeletion(ProjectDeleteOutcome.NotFound);
        }

        var active = (long)(await ScalarAsync(
            "SELECT count(*) FROM tasks WHERE project_id = @id AND status IN ('queued', 'running', 'waiting_human', 'paused')"))!;
        if (active > 0)
        {
            return new ProjectDeletion(ProjectDeleteOutcome.ActiveTasks, (int)active);
        }

        if (await ScalarAsync("SELECT status FROM project_checks WHERE project_id = @id FOR UPDATE") is "running")
        {
            return new ProjectDeletion(ProjectDeleteOutcome.CheckRunning);
        }

        // Children before parents. memory_events is append-only; the setting lets this one transaction delete the
        // project's events (V0016).
        await using (var delete = new NpgsqlCommand(
            """
            SELECT set_config('factory.deleting_project', @id::text, true);
            DELETE FROM memory_receipts WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM memory_candidates WHERE project_id = @id OR task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM memory_harvests WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM memory_events WHERE project_id = @id;
            DELETE FROM memory_fact_versions WHERE fact_id IN (SELECT id FROM memory_facts WHERE project_id = @id);
            DELETE FROM memory_facts WHERE project_id = @id;
            DELETE FROM token_usage WHERE project_id = @id OR task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM agent_logs WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM acceptance_reports WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM plan_drafts WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM notifications WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM task_events WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM human_actions WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM step_executions WHERE step_run_id IN (SELECT id FROM step_runs WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id));
            DELETE FROM step_runs WHERE task_id IN (SELECT id FROM tasks WHERE project_id = @id);
            DELETE FROM tasks WHERE project_id = @id;
            DELETE FROM profile_repo_changes WHERE project_id = @id;
            DELETE FROM project_checks WHERE project_id = @id;
            DELETE FROM project_variables WHERE project_id = @id;
            DELETE FROM project_notification_recipients WHERE project_id = @id;
            DELETE FROM project_files WHERE version_id IN (SELECT id FROM project_file_versions WHERE project_id = @id);
            DELETE FROM project_file_versions WHERE project_id = @id;
            DELETE FROM project_profiles WHERE project_id = @id;
            DELETE FROM projects WHERE id = @id;
            """,
            connection,
            transaction))
        {
            delete.Parameters.AddWithValue("id", id);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ProjectDeletion(ProjectDeleteOutcome.Deleted);
    }

    private static Project Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        DbValues.Scm.FromDb(reader.GetString(3)),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.GetFieldValue<DateTimeOffset>(7))
    {
        EvalRunId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
    };
}
