using Factory.Domain.Profiles;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>
/// The files the factory stores for a project (T-036): its source switch and immutable versions of the whole file tree.
/// </summary>
public sealed class ProjectFilesRepository(NpgsqlDataSource dataSource)
{
    private const string VersionColumns =
        "v.project_id, v.version, v.origin, v.created_at, " +
        "(SELECT count(*)::int FROM project_files f WHERE f.version_id = v.id), " +
        "(SELECT coalesce(sum(length(f.content)), 0)::bigint FROM project_files f WHERE f.version_id = v.id)";

    /// <summary>Where the project's files come from; null when there is no such project.</summary>
    public async Task<FilesSource?> GetSourceAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT files_source FROM projects WHERE id = @project_id");
        command.Parameters.AddWithValue("project_id", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) is string source ? DbValues.FilesSource.FromDb(source) : null;
    }

    public async Task SetSourceAsync(long projectId, FilesSource source, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE projects SET files_source = @source, updated_at = now() WHERE id = @project_id");
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("source", DbValues.FilesSource.ToDb(source));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new InvalidOperationException($"Project {projectId} does not exist.");
        }
    }

    /// <summary>Versions of a project, newest first.</summary>
    public async Task<IReadOnlyList<ProjectFilesVersion>> ListVersionsAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {VersionColumns} FROM project_file_versions v WHERE v.project_id = @project_id ORDER BY v.version DESC");
        command.Parameters.AddWithValue("project_id", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new List<ProjectFilesVersion>();
        while (await reader.ReadAsync(cancellationToken))
        {
            versions.Add(ReadVersion(reader));
        }

        return versions;
    }

    public async Task<ProjectFilesVersion?> GetVersionAsync(long projectId, int? version = null, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {VersionColumns} FROM project_file_versions v
            WHERE v.project_id = @project_id AND (@version::int IS NULL OR v.version = @version)
            ORDER BY v.version DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Integer) { Value = (object?)version ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadVersion(reader) : null;
    }

    /// <summary>The files of a version; an empty tree when the project has no such version.</summary>
    public async Task<ProjectFileTree> GetFilesAsync(long projectId, int version, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT f.path, f.content, f.executable
            FROM project_files f JOIN project_file_versions v ON v.id = f.version_id
            WHERE v.project_id = @project_id AND v.version = @version
            ORDER BY f.path
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("version", version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var files = new List<ProjectFile>();
        while (await reader.ReadAsync(cancellationToken))
        {
            files.Add(new ProjectFile(reader.GetString(0), reader.GetFieldValue<byte[]>(1), reader.GetBoolean(2)));
        }

        return new ProjectFileTree(files);
    }

    /// <summary>
    /// Saves <paramref name="tree"/> as the next version only if the current one is still <paramref name="basedOn"/>
    /// (0: the project has none yet), checked under the project's lock. Null when it is not.
    /// </summary>
    public async Task<ProjectFilesVersion?> AddVersionIfCurrentAsync(
        long projectId, int basedOn, FilesOrigin origin, ProjectFileTree tree, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockProject = new NpgsqlCommand("SELECT 1 FROM projects WHERE id = @project_id FOR UPDATE", connection, transaction))
        {
            lockProject.Parameters.AddWithValue("project_id", projectId);
            if (await lockProject.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Project {projectId} does not exist.");
            }
        }

        await using (var current = new NpgsqlCommand(
            "SELECT coalesce(max(version), 0) FROM project_file_versions WHERE project_id = @project_id", connection, transaction))
        {
            current.Parameters.AddWithValue("project_id", projectId);
            if ((int)(await current.ExecuteScalarAsync(cancellationToken))! != basedOn)
            {
                return null;
            }
        }

        long versionId;
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO project_file_versions (project_id, version, origin) VALUES (@project_id, @version, @origin) RETURNING id",
            connection, transaction))
        {
            insert.Parameters.AddWithValue("project_id", projectId);
            insert.Parameters.AddWithValue("version", basedOn + 1);
            insert.Parameters.AddWithValue("origin", DbValues.FilesOrigin.ToDb(origin));
            versionId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        if (tree.Count > 0)
        {
            await using var files = new NpgsqlCommand(
                """
                INSERT INTO project_files (version_id, path, content, executable)
                SELECT @version_id, f.path, f.content, f.executable
                FROM unnest(@paths, @contents, @executables) AS f(path, content, executable)
                """,
                connection, transaction);
            files.Parameters.AddWithValue("version_id", versionId);
            files.Parameters.AddWithValue("paths", tree.Files.Select(f => f.Path).ToArray());
            files.Parameters.Add(new NpgsqlParameter("contents", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = tree.Files.Select(f => f.Content).ToArray() });
            files.Parameters.AddWithValue("executables", tree.Files.Select(f => f.Executable).ToArray());
            await files.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ProjectFilesVersion(projectId, basedOn + 1, origin, tree.Count, tree.Bytes, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Pins the file version a step works with and returns the pinned one: the first run of the step records
    /// <paramref name="version"/>, a later run of the same step (a lost lease, Planning resuming its drafts) keeps
    /// what the first one used, so one step never mixes two versions.
    /// </summary>
    public async Task<int> PinStepFilesVersionAsync(long stepRunId, int version, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE step_runs SET files_version = COALESCE(files_version, @version) WHERE id = @id RETURNING files_version");
        command.Parameters.AddWithValue("id", stepRunId);
        command.Parameters.AddWithValue("version", version);
        return await command.ExecuteScalarAsync(cancellationToken) is int pinned
            ? pinned
            : throw new InvalidOperationException($"Step run {stepRunId} is gone.");
    }


    private static ProjectFilesVersion ReadVersion(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt32(1),
        DbValues.FilesOrigin.FromDb(reader.GetString(2)),
        reader.GetInt32(4),
        reader.GetInt64(5),
        reader.GetFieldValue<DateTimeOffset>(3));
}
