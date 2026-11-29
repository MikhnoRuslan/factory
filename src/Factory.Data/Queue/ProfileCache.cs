using System.Collections.Concurrent;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Npgsql;

namespace Factory.Data.Queue;

/// <summary>A profile version with the route built from it.</summary>
public sealed record LoadedProfile(int Version, FactoryProfile Profile, TaskPipeline Pipeline);

/// <summary>
/// Profiles by (project, version). A saved version never changes, so it is loaded and its route built once per
/// process. Reads go through the caller's connection: renting a second one inside a transaction could starve the pool.
/// </summary>
public sealed class ProfileCache
{
    private readonly ConcurrentDictionary<(long Project, int Version), LoadedProfile> _profiles = new();

    internal async Task<LoadedProfile> GetAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, int version, CancellationToken cancellationToken)
    {
        if (_profiles.TryGetValue((projectId, version), out var cached))
        {
            return cached;
        }

        await using var command = new NpgsqlCommand(
            "SELECT profile::text FROM project_profiles WHERE project_id = @project_id AND version = @version",
            connection,
            transaction);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("version", version);
        var json = (string?)await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Project {projectId} has no profile version {version}.");

        var result = ProfileLoader.FromJson(json);
        if (!result.IsValid)
        {
            // Profiles are validated before they are saved; a stored one that fails is a bug or a manual edit.
            throw new InvalidOperationException(
                $"Stored profile {version} of project {projectId} is invalid: {string.Join("; ", result.Errors)}");
        }

        var loaded = new LoadedProfile(version, result.Profile!, new TaskPipeline(result.Profile!.ToPipelineOptions()));
        return _profiles.GetOrAdd((projectId, version), loaded);
    }

    /// <summary>The project's current profile: new tasks are admitted with it.</summary>
    internal async Task<LoadedProfile> GetCurrentAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT max(version) FROM project_profiles WHERE project_id = @project_id", connection, transaction);
        command.Parameters.AddWithValue("project_id", projectId);
        var version = await command.ExecuteScalarAsync(cancellationToken) as int?
            ?? throw new InvalidOperationException($"Project {projectId} has no profile.");
        return await GetAsync(connection, transaction, projectId, version, cancellationToken);
    }
}
