using System.Text.Json.Serialization;

namespace Factory.Domain;

public enum Scm
{
    [JsonStringEnumMemberName("github")]
    GitHub,
    Bitbucket,

    /// <summary>A bare repository on this machine; publishing records a local pull request (eval runs, T-027).</summary>
    Local,
}

public sealed record Project(
    long Id,
    string Name,
    string Color,
    Scm Scm,
    string RepoUrl,
    string DefaultBranch,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The eval run this project was made for: hidden from the screens, with memory that starts empty and learns nothing.</summary>
    public long? EvalRunId { get; init; }
}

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
