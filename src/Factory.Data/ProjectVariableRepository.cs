using System.Globalization;
using System.Security.Cryptography;
using Factory.Domain.Variables;
using Npgsql;

namespace Factory.Data;

/// <summary>A project variable with who changed it last and when.</summary>
public sealed record StoredVariable(ProjectVariable Variable, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>
/// A variable to save. A null <paramref name="Value"/> keeps the stored value of <paramref name="Previous"/> (the name it
/// had) or of <paramref name="Name"/>; a secret made visible needs its value again.
/// </summary>
public sealed record VariableChange(string Name, string? Value, bool Secret, bool ForAgents, string? Previous = null);

/// <summary>A set of variables refused as a whole: <see cref="Code"/> is the error code, <see cref="Name"/> the variable.</summary>
public sealed class VariablesRejectedException(string code, string name) : Exception($"{code}: {name}")
{
    public string Code { get; } = code;

    public string Name { get; } = name;
}

/// <summary>
/// A project's environment variables (T-045), encrypted with <see cref="VariableCipher"/>. The whole set is saved at
/// once under a lock of the project, so two saves never mix; a variable that did not change keeps its time and author.
/// </summary>
public sealed class ProjectVariableRepository(NpgsqlDataSource dataSource, VariableCipher cipher)
{
    private const string Columns = "name, value, secret, for_agents, updated_at, updated_by";

    public async Task<IReadOnlyList<StoredVariable>> ListAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM project_variables WHERE project_id = @project ORDER BY name");
        command.Parameters.AddWithValue("project", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadAsync(reader, projectId, cancellationToken);
    }

    /// <summary>The variables as the project's commands get them.</summary>
    public async Task<IReadOnlyList<ProjectVariable>> ValuesAsync(long projectId, CancellationToken cancellationToken = default) =>
        [.. (await ListAsync(projectId, cancellationToken)).Select(v => v.Variable)];

    /// <summary>A keyed digest of names, values and flags: a result computed with other variables is not reused.</summary>
    public string Fingerprint(IReadOnlyList<ProjectVariable> variables) => cipher.Digest(ProjectVariables.Canonical(variables));

    /// <summary>
    /// Replaces the project's variables with <paramref name="changes"/> and returns them as stored. Throws
    /// <see cref="VariablesRejectedException"/> when the set is not valid or a kept value is not there.
    /// </summary>
    public async Task<IReadOnlyList<StoredVariable>> SaveAsync(
        long projectId, IReadOnlyList<VariableChange> changes, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The project's row is the lock: a set that has no rows yet has nothing else to lock.
        await using (var lockProject = new NpgsqlCommand("SELECT 1 FROM projects WHERE id = @project FOR UPDATE", connection, transaction))
        {
            lockProject.Parameters.AddWithValue("project", projectId);
            if (await lockProject.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Project {projectId} does not exist.");
            }
        }

        Dictionary<string, ProjectVariable> existing;
        await using (var select = new NpgsqlCommand($"SELECT {Columns} FROM project_variables WHERE project_id = @project", connection, transaction))
        {
            select.Parameters.AddWithValue("project", projectId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            existing = (await ReadAsync(reader, projectId, cancellationToken)).ToDictionary(v => v.Variable.Name, v => v.Variable, StringComparer.Ordinal);
        }

        var variables = new List<ProjectVariable>();
        foreach (var change in changes)
        {
            var value = change.Value;
            if (value is null)
            {
                if (!existing.TryGetValue(change.Previous ?? change.Name, out var old) || (old.Secret && !change.Secret))
                {
                    throw new VariablesRejectedException("variable_value_missing", change.Name);
                }

                value = old.Value;
            }

            variables.Add(new ProjectVariable(change.Name, value, change.Secret, change.ForAgents));
        }

        if (ProjectVariables.Validate(variables) is { } problem)
        {
            throw new VariablesRejectedException(problem.Code, problem.Name ?? "");
        }

        await using (var delete = new NpgsqlCommand(
            "DELETE FROM project_variables WHERE project_id = @project AND NOT (name = ANY(@names))", connection, transaction))
        {
            delete.Parameters.AddWithValue("project", projectId);
            delete.Parameters.AddWithValue("names", variables.Select(v => v.Name).ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var variable in variables.Where(v => !existing.TryGetValue(v.Name, out var old) || old != v))
        {
            await using var upsert = new NpgsqlCommand(
                """
                INSERT INTO project_variables (project_id, name, value, secret, for_agents, updated_by)
                VALUES (@project, @name, @value, @secret, @for_agents, @actor)
                ON CONFLICT (project_id, name) DO UPDATE
                SET value = EXCLUDED.value, secret = EXCLUDED.secret, for_agents = EXCLUDED.for_agents,
                    updated_at = now(), updated_by = EXCLUDED.updated_by
                """, connection, transaction);
            upsert.Parameters.AddWithValue("project", projectId);
            upsert.Parameters.AddWithValue("name", variable.Name);
            upsert.Parameters.AddWithValue("value", cipher.Encrypt(variable.Value, Context(projectId, variable.Name, variable.Secret, variable.ForAgents)));
            upsert.Parameters.AddWithValue("secret", variable.Secret);
            upsert.Parameters.AddWithValue("for_agents", variable.ForAgents);
            upsert.Parameters.AddWithValue("actor", actor);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        IReadOnlyList<StoredVariable> saved;
        await using (var reread = new NpgsqlCommand($"SELECT {Columns} FROM project_variables WHERE project_id = @project ORDER BY name", connection, transaction))
        {
            reread.Parameters.AddWithValue("project", projectId);
            await using var reader = await reread.ExecuteReaderAsync(cancellationToken);
            saved = await ReadAsync(reader, projectId, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    /// <summary>What a value is bound to: moving it to another project or name, or changing its flags, breaks it.</summary>
    private static string Context(long projectId, string name, bool secret, bool forAgents) =>
        string.Create(CultureInfo.InvariantCulture, $"{projectId}\0{name}\0{secret}\0{forAgents}");

    private async Task<IReadOnlyList<StoredVariable>> ReadAsync(NpgsqlDataReader reader, long projectId, CancellationToken cancellationToken)
    {
        var variables = new List<StoredVariable>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            var secret = reader.GetBoolean(2);
            var forAgents = reader.GetBoolean(3);
            string value;
            try
            {
                value = cipher.Decrypt(reader.GetFieldValue<byte[]>(1), Context(projectId, name, secret, forAgents));
            }
            catch (CryptographicException e)
            {
                throw new InvalidOperationException(
                    $"Variable {name} of project {projectId} cannot be decrypted: the variables key is not the one it was saved with, or the row was changed outside the factory.", e);
            }

            variables.Add(new StoredVariable(new ProjectVariable(name, value, secret, forAgents), reader.GetFieldValue<DateTimeOffset>(4), reader.GetString(5)));
        }

        return variables;
    }
}
