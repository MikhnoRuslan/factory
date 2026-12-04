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
    public const int LatestVersion = 5;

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
        new ProfileMigration(3, "tasks.labels names the labels of Jira and GitHub Issues alike; tasks.github is gone", MoveLabels),
        // Nothing to rewrite: a document without them gets the factory's defaults (T-041).
        new ProfileMigration(4, "risk of a change: acceptance.change_size, acceptance.security.policies.risk, steps.critic.second_reviewer, steps.judge.skip_on_low_risk", _ => { }),
    ]);

    /// <summary>
    /// The Jira label names move to <c>tasks.labels</c>; GitHub's trigger label moves there only when Jira named none,
    /// since one set of labels now serves both. A name the new rules would refuse (spaces, a clash with another label,
    /// say a GitHub trigger <c>agent-done</c>) is dropped for the default rather than making a stored profile invalid.
    /// </summary>
    private static void MoveLabels(JsonObject document)
    {
        if (document["tasks"] is not JsonObject tasks)
        {
            return;
        }

        string[] keys = ["trigger", "question", "blocked", "failed", "done"];
        var defaults = IssueLabelNames.Of(null).All.Select(l => l.Name).ToArray();
        var chosen = (string[])defaults.Clone();
        var moved = new bool[keys.Length];
        void Offer(int index, JsonNode? value)
        {
            if (!moved[index] && value is JsonValue text && text.TryGetValue<string>(out var name) && IssueLabelNames.IsValid(name.Trim()))
            {
                chosen[index] = name.Trim();
                moved[index] = true;
            }
        }

        if (tasks["jira"] is JsonObject jira)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                Offer(i, jira[keys[i] + "_label"]);
                jira.Remove(keys[i] + "_label");
            }
        }

        if (tasks["github"] is JsonObject github)
        {
            Offer(0, github["trigger_label"]);
        }

        tasks.Remove("github");

        // A moved name that clashes with another label goes back to its default; defaults never clash with each other.
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < keys.Length; i++)
            {
                if (moved[i] && Enumerable.Range(0, keys.Length).Any(j => j != i && string.Equals(chosen[i], chosen[j], StringComparison.OrdinalIgnoreCase)))
                {
                    (chosen[i], moved[i], changed) = (defaults[i], false, true);
                }
            }
        }

        if (moved.Any(m => m) && !tasks.ContainsKey("labels"))
        {
            tasks["labels"] = new JsonObject([.. keys.Index().Where(k => moved[k.Index]).Select(k => KeyValuePair.Create(k.Item, (JsonNode?)chosen[k.Index]))]);
        }
    }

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
