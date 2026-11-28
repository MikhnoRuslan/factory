namespace Factory.Domain;

public enum Scm
{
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
/// One saved version of a project profile. The document is kept as JSON until the profile model lands (T-006).
/// </summary>
public sealed record ProjectProfile(
    long ProjectId,
    int Version,
    ProfileSource Source,
    string? RepoCommit,
    string ProfileJson,
    DateTimeOffset CreatedAt);
