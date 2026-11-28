using Factory.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public sealed class ProfileRepository(NpgsqlDataSource dataSource)
{
    private const string Columns = "project_id, version, source, repo_commit, profile::text, created_at";

    /// <summary>
    /// Saves a new profile version and returns it. Concurrent saves of the same project are serialized by a row lock
    /// on the project, so versions stay gapless. The next version is read in a separate statement after the lock is
    /// taken: under READ COMMITTED a statement that waited for the lock still sees its own start-time snapshot.
    /// </summary>
    public async Task<ProjectProfile> AddVersionAsync(
        long projectId,
        ProfileSource source,
        string profileJson,
        string? repoCommit = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockProject = new NpgsqlCommand(
            "SELECT 1 FROM projects WHERE id = @project_id FOR UPDATE", connection, transaction))
        {
            lockProject.Parameters.AddWithValue("project_id", projectId);
            if (await lockProject.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Project {projectId} does not exist.");
            }
        }

        int next;
        await using (var nextVersion = new NpgsqlCommand(
            "SELECT coalesce(max(version), 0) + 1 FROM project_profiles WHERE project_id = @project_id",
            connection,
            transaction))
        {
            nextVersion.Parameters.AddWithValue("project_id", projectId);
            next = (int)(await nextVersion.ExecuteScalarAsync(cancellationToken))!;
        }

        var profile = await InsertVersionAsync(
            connection, transaction, projectId, next, source, profileJson, repoCommit, cancellationToken);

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
}
