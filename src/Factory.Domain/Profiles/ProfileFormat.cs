using System.Text.Json.Nodes;

namespace Factory.Domain.Profiles;

/// <summary>One step of the format: turns a document of version <see cref="From"/> into version From + 1.</summary>
public sealed record ProfileMigration(int From, string Description, Action<JsonObject> Apply);

/// <summary>
/// Versions of the <c>factory.yaml</c> format. A document of an older version is migrated step by step before the
/// schema check, so a repository never has to be rewritten when the factory moves on; a newer version than the
/// factory knows is an error. Stored profiles go through the same path when read.
/// </summary>
public sealed class ProfileFormat
{
    public const int LatestVersion = 3;

    private readonly Dictionary<int, ProfileMigration> _migrations;

    public ProfileFormat(int currentVersion, IReadOnlyList<ProfileMigration> migrations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(currentVersion, 1);
        _migrations = migrations.ToDictionary(m => m.From);
        for (var version = 1; version < currentVersion; version++)
        {
            if (!_migrations.ContainsKey(version))
            {
                throw new ArgumentException($"No migration from format version {version}.", nameof(migrations));
            }
        }

        CurrentVersion = currentVersion;
    }

    /// <summary>The factory's format and its migrations.</summary>
    public static ProfileFormat Default { get; } = new(LatestVersion,
    [
        new ProfileMigration(1, "steps.planning.alt_plan became second_plan (T-034: two plans and a synthesis)", document =>
        {
            if (document["steps"] is JsonObject { } steps && steps["planning"] is JsonObject planning
                && planning["alt_plan"] is { } alt && !planning.ContainsKey("second_plan"))
            {
                planning.Remove("alt_plan");
                planning["second_plan"] = alt;
            }
        }),
        // Nothing to rewrite: a document without release.branch gets the factory's default template.
        new ProfileMigration(2, "release.branch names the branch of a ticket task (T-047), feature/{key} by default", _ => { }),
    ]);

    public int CurrentVersion { get; }

    /// <summary>
    /// Brings the document to <see cref="CurrentVersion"/> in place. A missing or non-integer version is left to the
    /// schema, which reports it with the right code.
    /// </summary>
    internal ProfileError? Upgrade(JsonObject document)
    {
        if (document["version"] is not JsonValue value || !value.TryGetValue<long>(out var version) || version < 1)
        {
            return null;
        }

        if (version > CurrentVersion)
        {
            return new ProfileError("version", ProfileErrorCodes.VersionUnsupported,
                new Dictionary<string, object> { ["version"] = version, ["max"] = CurrentVersion });
        }

        for (var from = (int)version; from < CurrentVersion; from++)
        {
            _migrations[from].Apply(document);
            document["version"] = from + 1;
        }

        return null;
    }
}
