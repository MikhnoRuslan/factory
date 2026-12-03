using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public enum ProjectCheckStatus
{
    Requested,
    Running,
    Done,

    /// <summary>The check itself could not run (the repository could not be fetched); the reason is in the error.</summary>
    Failed,
}

/// <summary>A project's latest readiness check (T-035); <see cref="ReportJson"/> holds its items once it is done.</summary>
public sealed record ProjectCheck(
    long ProjectId,
    ProjectCheckStatus Status,
    int ProfileVersion,
    string? Commit,
    string? ReportJson,
    string? Error,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? ProgressJson = null);

/// <summary>The latest readiness check of each project (T-035): asked for, claimed by the worker, finished.</summary>
public sealed class ProjectCheckRepository(NpgsqlDataSource dataSource)
{
    public const string Channel = "project_checks";

    private const string Columns = "project_id, status, profile_version, commit, report, error, requested_at, started_at, finished_at, progress";

    /// <summary>
    /// Asks for a check of the project's profile version; false when one is already asked for (it reads the profile when
    /// it starts) or running (it runs once more when it finishes: it may have read the profile before the change).
    /// </summary>
    public async Task<bool> RequestAsync(long projectId, int profileVersion, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH rerun AS (
                UPDATE project_checks SET rerun = true WHERE project_id = @project AND status = 'running' RETURNING project_id)
            INSERT INTO project_checks (project_id, status, profile_version)
            SELECT @project, 'requested', @version WHERE NOT EXISTS (SELECT 1 FROM rerun)
            ON CONFLICT (project_id) DO UPDATE
            SET status = 'requested', profile_version = EXCLUDED.profile_version, requested_at = now(), started_at = NULL,
                finished_at = NULL, error = NULL
            WHERE project_checks.status NOT IN ('requested', 'running')
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("version", profileVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Takes the oldest asked-for check and marks it running; null when none waits.</summary>
    public async Task<ProjectCheck?> ClaimAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE project_checks SET status = 'running', started_at = now(), progress = NULL
            WHERE project_id = (
                SELECT project_id FROM project_checks WHERE status = 'requested' ORDER BY requested_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>
    /// Asks again for the checks a stopped factory left running: one process runs checks, so at its start nothing runs.
    /// </summary>
    public async Task<int> RequeueRunningAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE project_checks SET status = 'requested', started_at = NULL, rerun = false, progress = NULL WHERE status = 'running'");
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Records the checked version and commit, and the items (JSON); or why the check could not run. A check asked for
    /// again meanwhile goes back to the queue with these items shown until the next run replaces them.
    /// </summary>
    public async Task FinishAsync(long projectId, int profileVersion, string? commit, string? reportJson, string? error, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE project_checks
            SET status = CASE WHEN rerun THEN 'requested' ELSE @status END,
                requested_at = CASE WHEN rerun THEN now() ELSE requested_at END,
                started_at = CASE WHEN rerun THEN NULL ELSE started_at END,
                rerun = false, progress = NULL,
                profile_version = @version, commit = @commit, report = @report, error = @error, finished_at = now()
            WHERE project_id = @project AND status = 'running'
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("status", error is null ? "done" : "failed");
        command.Parameters.AddWithValue("version", profileVersion);
        command.Parameters.Add(new NpgsqlParameter("commit", NpgsqlDbType.Text) { Value = (object?)commit ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("report", NpgsqlDbType.Jsonb) { Value = (object?)reportJson ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>How far the running check got (JSON of <c>ReadinessProgress</c>); the screen follows it live.</summary>
    public async Task ProgressAsync(long projectId, string progressJson, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("UPDATE project_checks SET progress = @progress WHERE project_id = @project AND status = 'running'");
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.Add(new NpgsqlParameter("progress", NpgsqlDbType.Jsonb) { Value = progressJson });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ProjectCheck?> GetAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM project_checks WHERE project_id = @project");
        command.Parameters.AddWithValue("project", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The projects whose check is running now: their test services are not an ended task's leftovers.</summary>
    public async Task<IReadOnlySet<long>> RunningAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT project_id FROM project_checks WHERE status = 'running'");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var running = new HashSet<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            running.Add(reader.GetInt64(0));
        }

        return running;
    }

    private static ProjectCheck Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        DbValues.ProjectCheckStatus.FromDb(reader.GetString(1)),
        reader.GetInt32(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetString(9));
}
