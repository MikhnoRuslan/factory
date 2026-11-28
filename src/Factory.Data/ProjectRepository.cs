using Factory.Domain;
using Npgsql;

namespace Factory.Data;

public sealed class ProjectRepository(NpgsqlDataSource dataSource)
{
    private const string Columns = "id, name, color, scm, repo_url, default_branch, created_at, updated_at";

    /// <summary>Creates a project with its first profile version in one transaction.</summary>
    public async Task<Project> AddAsync(
        NewProject project,
        ProfileSource profileSource,
        string profileJson,
        string? repoCommit = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Project created;
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO projects (name, color, scm, repo_url, default_branch)
            VALUES (@name, @color, @scm, @repo_url, @default_branch)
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

    public async Task<IReadOnlyList<Project>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM projects ORDER BY name");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var result = new List<Project>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    private static Project Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        DbValues.Scm.FromDb(reader.GetString(3)),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.GetFieldValue<DateTimeOffset>(7));
}
