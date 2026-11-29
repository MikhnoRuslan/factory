using System.Text.Json.Serialization;

namespace Factory.Domain;

public enum Scm
{
    [JsonStringEnumMemberName("github")]
    GitHub,
    Bitbucket,
}

public sealed record Project(
    long Id,
    string Name,
    string Color,
    Scm Scm,
    string RepoUrl,
    string DefaultBranch,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record NewProject(string Name, string Color, Scm Scm, string RepoUrl, string DefaultBranch);

/// <summary>Where a profile version came from (ADR-0009).</summary>
public enum ProfileSource
{
    /// <summary>The factory's default profile.</summary>
    Default,

    /// <summary>Imported from <c>.factory/</c> in the project repository.</summary>
    Repo,

    /// <summary>Saved in the project settings screen.</summary>
    Ui,
}

/// <summary>
/// One saved version of a project profile: the canonical <c>factory.yaml</c> document as JSON. Load it with
/// <see cref="Profiles.ProfileLoader.FromJson"/>, which also migrates documents of an older format version.
/// </summary>
public sealed record ProjectProfile(
    long ProjectId,
    int Version,
    ProfileSource Source,
    string? RepoCommit,
    string ProfileJson,
    DateTimeOffset CreatedAt);

/// <summary>
/// <c>.factory/</c> changed in the repository and waits for import (ADR-0009): either a valid profile with the diff
/// against the current one, or the errors that keep it from being imported.
/// </summary>
public sealed record ProfileRepoChange(
    long ProjectId,
    string RepoCommit,
    string? ProfileJson,
    string? Diff,
    string? ErrorsJson,
    DateTimeOffset DetectedAt)
{
    public bool CanImport => ProfileJson is not null;
}
