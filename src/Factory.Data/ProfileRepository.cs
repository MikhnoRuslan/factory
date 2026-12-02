using Factory.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public sealed class ProfileRepository(NpgsqlDataSource dataSource)
{
    private const string Columns = "project_id, version, source, repo_commit, profile::text, created_at";
    private const string ChangeColumns = "project_id, repo_commit, profile::text, diff, errors::text, detected_at";

    /// <summary>Saves a new profile version and returns it; concurrent saves of a project get consecutive versions.</summary>
    public async Task<ProjectProfile> AddVersionAsync(
        long projectId,
        ProfileSource source,
        string profileJson,
        string? repoCommit = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await LockProjectAsync(connection, transaction, projectId, cancellationToken);
        var profile = await AddNextVersionAsync(
            connection, transaction, projectId, source, profileJson, repoCommit, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return profile;
    }

    /// <summary>
    /// Saves a new version only if the current one is still <paramref name="basedOn"/>, checked under the project's
    /// lock: an editor that saves a whole profile must not undo a version saved after it loaded. Null when it is not.
    /// </summary>
    public async Task<ProjectProfile?> AddVersionIfCurrentAsync(
        long projectId,
        int basedOn,
        ProfileSource source,
        string profileJson,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await LockProjectAsync(connection, transaction, projectId, cancellationToken);
        await using (var current = new NpgsqlCommand(
            "SELECT max(version) FROM project_profiles WHERE project_id = @project_id", connection, transaction))
        {
            current.Parameters.AddWithValue("project_id", projectId);
            if (await current.ExecuteScalarAsync(cancellationToken) is not int version || version != basedOn)
            {
                return null;
            }
        }

        var profile = await AddNextVersionAsync(connection, transaction, projectId, source, profileJson, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return profile;
    }

    public async Task<ProjectProfile?> GetCurrentAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM project_profiles WHERE project_id = @project_id ORDER BY version DESC LIMIT 1");
        command.Parameters.AddWithValue("project_id", projectId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<ProjectProfile?> GetVersionAsync(long projectId, int version, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM project_profiles WHERE project_id = @project_id AND version = @version");
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("version", version);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The latest version from one source, e.g. the last import from the repository.</summary>
    public async Task<ProjectProfile?> GetLatestAsync(long projectId, ProfileSource source, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {Columns} FROM project_profiles
            WHERE project_id = @project_id AND source = @source
            ORDER BY version DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("source", DbValues.ProfileSource.ToDb(source));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>
    /// Records that <c>.factory/</c> changed: a valid profile with its diff, or the errors that keep it out. Replaces
    /// the pending change of the project; the detection time moves only when the commit does.
    /// </summary>
    /// <param name="basedOnVersion">
    /// The profile version the check compared the repository with. If a version was saved since (an import, a save
    /// in the UI), the check is stale and nothing is recorded: otherwise a change imported meanwhile would come back.
    /// </param>
    /// <returns>The recorded change, or null when the check was stale.</returns>
    public async Task<ProfileRepoChange?> SaveRepoChangeAsync(
        long projectId,
        int basedOnVersion,
        string repoCommit,
        string? profileJson,
        string? diff,
        string? errorsJson,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await IsCurrentVersionAsync(connection, transaction, projectId, basedOnVersion, cancellationToken))
        {
            return null;
        }

        ProfileRepoChange change;
        await using (var command = new NpgsqlCommand(
            $"""
            INSERT INTO profile_repo_changes AS c (project_id, repo_commit, profile, diff, errors)
            VALUES (@project_id, @repo_commit, @profile, @diff, @errors)
            ON CONFLICT (project_id) DO UPDATE SET
                repo_commit = excluded.repo_commit,
                profile = excluded.profile,
                diff = excluded.diff,
                errors = excluded.errors,
                detected_at = CASE WHEN c.repo_commit = excluded.repo_commit THEN c.detected_at ELSE now() END
            RETURNING {ChangeColumns}
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("project_id", projectId);
            command.Parameters.AddWithValue("repo_commit", repoCommit);
            command.Parameters.AddWithValue("profile", NpgsqlDbType.Jsonb, (object?)profileJson ?? DBNull.Value);
            command.Parameters.AddWithValue("diff", (object?)diff ?? DBNull.Value);
            command.Parameters.AddWithValue("errors", NpgsqlDbType.Jsonb, (object?)errorsJson ?? DBNull.Value);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            change = ReadChange(reader);
        }

        await transaction.CommitAsync(cancellationToken);
        return change;
    }

    public async Task<ProfileRepoChange?> GetRepoChangeAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {ChangeColumns} FROM profile_repo_changes WHERE project_id = @project_id");
        command.Parameters.AddWithValue("project_id", projectId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadChange(reader) : null;
    }

    /// <summary>
    /// The repository matches the profile again: nothing waits for import. Like <see cref="SaveRepoChangeAsync"/>,
    /// does nothing when a version was saved after the check. Checks of one project are expected to run one at a
    /// time (one poller per project); this guard covers the race with imports and saves in the UI.
    /// </summary>
    public async Task<bool> ClearRepoChangeAsync(long projectId, int basedOnVersion, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await IsCurrentVersionAsync(connection, transaction, projectId, basedOnVersion, cancellationToken))
        {
            return false;
        }

        await using (var command = new NpgsqlCommand(
            "DELETE FROM profile_repo_changes WHERE project_id = @project_id", connection, transaction))
        {
            command.Parameters.AddWithValue("project_id", projectId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Imports the pending change as a new version (source <c>repo</c>) and removes it, in one transaction. Takes the
    /// commit the human saw: if a newer commit replaced the change meanwhile, or it cannot be imported, nothing is
    /// saved and the result is null.
    /// </summary>
    public async Task<ProjectProfile?> ImportRepoChangeAsync(long projectId, string repoCommit, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await LockProjectAsync(connection, transaction, projectId, cancellationToken);
        string? profileJson;
        await using (var take = new NpgsqlCommand(
            """
            DELETE FROM profile_repo_changes
            WHERE project_id = @project_id AND repo_commit = @repo_commit AND profile IS NOT NULL
            RETURNING profile::text
            """,
            connection,
            transaction))
        {
            take.Parameters.AddWithValue("project_id", projectId);
            take.Parameters.AddWithValue("repo_commit", repoCommit);
            profileJson = (string?)await take.ExecuteScalarAsync(cancellationToken);
        }

        if (profileJson is null)
        {
            return null;
        }

        var profile = await AddNextVersionAsync(
            connection, transaction, projectId, ProfileSource.Repo, profileJson, repoCommit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return profile;
    }

    /// <summary>
    /// Serializes saves of the same project by a row lock on it, so versions stay gapless. The next version is read
    /// in a separate statement after the lock is taken: under READ COMMITTED a statement that waited for the lock
    /// still sees its own start-time snapshot.
    /// </summary>
    private static async Task LockProjectAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var lockProject = new NpgsqlCommand(
            "SELECT 1 FROM projects WHERE id = @project_id FOR UPDATE", connection, transaction);
        lockProject.Parameters.AddWithValue("project_id", projectId);
        if (await lockProject.ExecuteScalarAsync(cancellationToken) is null)
        {
            throw new InvalidOperationException($"Project {projectId} does not exist.");
        }
    }

    /// <summary>Takes the project lock and tells whether <paramref name="version"/> is still the current profile.</summary>
    private static async Task<bool> IsCurrentVersionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, int version, CancellationToken cancellationToken)
    {
        await LockProjectAsync(connection, transaction, projectId, cancellationToken);
        await using var current = new NpgsqlCommand(
            "SELECT max(version) FROM project_profiles WHERE project_id = @project_id", connection, transaction);
        current.Parameters.AddWithValue("project_id", projectId);
        return await current.ExecuteScalarAsync(cancellationToken) is int latest && latest == version;
    }

    private static async Task<ProjectProfile> AddNextVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long projectId,
        ProfileSource source,
        string profileJson,
        string? repoCommit,
        CancellationToken cancellationToken)
    {
        int next;
        await using (var nextVersion = new NpgsqlCommand(
            "SELECT coalesce(max(version), 0) + 1 FROM project_profiles WHERE project_id = @project_id",
            connection,
            transaction))
        {
            nextVersion.Parameters.AddWithValue("project_id", projectId);
            next = (int)(await nextVersion.ExecuteScalarAsync(cancellationToken))!;
        }

        return await InsertVersionAsync(
            connection, transaction, projectId, next, source, profileJson, repoCommit, cancellationToken);
    }

    internal static async Task<ProjectProfile> InsertVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long projectId,
        int version,
        ProfileSource source,
        string profileJson,
        string? repoCommit,
        CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO project_profiles (project_id, version, source, repo_commit, profile)
            VALUES (@project_id, @version, @source, @repo_commit, @profile)
            RETURNING {Columns}
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("project_id", projectId);
        insert.Parameters.AddWithValue("version", version);
        insert.Parameters.AddWithValue("source", DbValues.ProfileSource.ToDb(source));
        insert.Parameters.AddWithValue("repo_commit", (object?)repoCommit ?? DBNull.Value);
        insert.Parameters.AddWithValue("profile", NpgsqlDbType.Jsonb, profileJson);

        await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Read(reader);
    }

    private static ProjectProfile Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt32(1),
        DbValues.ProfileSource.FromDb(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5));

    private static ProfileRepoChange ReadChange(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5));
}
