using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Factory.Domain.Profiles;

/// <summary>
/// The <c>.factory/</c> folder of a repository at a commit: text files by path relative to the folder
/// (<c>factory.yaml</c>, <c>hooks/check.sh</c>), with forward slashes. Whoever reads the repository (SCM, workspace)
/// fills it; binary files are left out.
/// </summary>
public sealed record FactoryFolder(string Commit, IReadOnlyDictionary<string, string> Files)
{
    public const string ProfileFile = "factory.yaml";
}

/// <summary>A profile ready to save as a version: where it came from, the document, and why it cannot be used.</summary>
public sealed record ProfileImportResult(
    ProfileSource Source,
    string? RepoCommit,
    JsonObject? Document,
    FactoryProfile? Profile,
    IReadOnlyList<ProfileError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public enum RepoCheckOutcome
{
    /// <summary>Nothing to import: the repository matches the current profile, or still holds what was imported last.</summary>
    Unchanged,

    /// <summary><c>.factory/</c> changed; the UI offers to import it, with the diff.</summary>
    Changed,

    /// <summary><c>.factory/</c> changed but cannot be imported; the UI shows the errors.</summary>
    Invalid,
}

public sealed record RepoCheck(
    RepoCheckOutcome Outcome,
    string RepoCommit,
    JsonObject? Document,
    ProfileDiff? Diff,
    IReadOnlyList<ProfileError> Errors);

/// <summary>
/// Import of <c>.factory/</c> when a project is connected and when the repository changes (ADR-0009). A missing
/// folder means the factory defaults; secrets anywhere in the folder and references to files that are not there
/// fail the import.
/// </summary>
public static partial class ProfileImport
{
    public static ProfileImportResult Import(FactoryFolder? folder, ProfileFormat? format = null)
    {
        // Every file is scanned, even in a folder without factory.yaml: a token in a hook is a leak either way.
        var secrets = folder?.Files
            .Where(f => f.Key != FactoryFolder.ProfileFile)
            .OrderBy(f => f.Key, StringComparer.Ordinal)
            .SelectMany(f => SecretScanner.ScanFile(f.Key, f.Value))
            .ToList() ?? [];

        if (folder is null || !folder.Files.TryGetValue(FactoryFolder.ProfileFile, out var yaml))
        {
            var defaults = ProfileLoader.Defaults();
            return secrets.Count > 0
                ? new ProfileImportResult(ProfileSource.Default, null, null, null, secrets)
                : new ProfileImportResult(ProfileSource.Default, null, defaults.Document, defaults.Profile, []);
        }

        var result = ProfileLoader.FromYaml(yaml, format);
        var errors = result.Errors.Concat(secrets).ToList();
        if (result.Profile is not null)
        {
            errors.AddRange(MissingFiles(result.Profile, folder).Select(e => e with { Line = result.Map.LineOf(e.Path) }));
        }

        return errors.Count > 0
            ? new ProfileImportResult(ProfileSource.Repo, folder.Commit, null, null, errors)
            : new ProfileImportResult(ProfileSource.Repo, folder.Commit, result.Document, result.Profile, []);
    }

    /// <summary>
    /// Compares <c>.factory/</c> at the repository head with the profile. Edits made in the UI on top of an import
    /// are not a repository change: only a repository that differs from both the current profile and the last
    /// imported one is offered for import.
    /// </summary>
    /// <param name="current">The current profile document.</param>
    /// <param name="lastImported">The latest version imported from the repository, if any.</param>
    /// <param name="folder"><c>.factory/</c> at the head of the default branch, with no files when the repository has none.</param>
    public static RepoCheck CheckRepository(JsonObject current, JsonObject? lastImported, FactoryFolder folder, ProfileFormat? format = null)
    {
        var import = Import(folder, format);
        if (!import.IsValid)
        {
            return new RepoCheck(RepoCheckOutcome.Invalid, folder.Commit, null, null, import.Errors);
        }

        var repo = import.Document!;
        if (JsonNode.DeepEquals(repo, current) || (lastImported is not null && JsonNode.DeepEquals(repo, lastImported)))
        {
            return new RepoCheck(RepoCheckOutcome.Unchanged, folder.Commit, null, null, []);
        }

        // A repository without .factory/ only matters if its profile came from there; otherwise it is just a
        // project configured in the UI.
        if (import.Source == ProfileSource.Default && lastImported is null)
        {
            return new RepoCheck(RepoCheckOutcome.Unchanged, folder.Commit, null, null, []);
        }

        return new RepoCheck(RepoCheckOutcome.Changed, folder.Commit, repo, ProfileDiff.Compare(current, repo), []);
    }

    /// <summary>Prompt files, scripts and skill folders the profile points to inside <c>.factory/</c>.</summary>
    private static IEnumerable<ProfileError> MissingFiles(FactoryProfile profile, FactoryFolder folder)
    {
        bool Exists(string path) => folder.Files.ContainsKey(path);
        bool FolderExists(string path) => folder.Files.Keys.Any(k => k.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal));
        ProfileError Missing(string at, string file) =>
            new(at, ProfileErrorCodes.FileMissing, new Dictionary<string, object> { ["file"] = file });

        for (var i = 0; i < profile.CustomSteps.Count; i++)
        {
            var step = profile.CustomSteps[i];
            if (step.Prompt is { } prompt && FilePath().IsMatch(prompt) && !Exists(prompt))
            {
                yield return Missing($"custom_steps[{i}].prompt", prompt);
            }

            if (ScriptOf(step.Run) is { } script && !Exists(script))
            {
                yield return Missing($"custom_steps[{i}].run", script);
            }
        }

        for (var i = 0; i < profile.Hooks.Count; i++)
        {
            if (ScriptOf(profile.Hooks[i].Run) is { } script && !Exists(script))
            {
                yield return Missing($"hooks[{i}].run", script);
            }
        }

        for (var i = 0; i < profile.Skills.Count; i++)
        {
            var path = profile.Skills[i].Path;
            if (!FolderExists(path) && !Exists(path))
            {
                yield return Missing($"skills[{i}].path", path);
            }
        }
    }

    /// <summary>The script a command starts, when it is one of <c>.factory/hooks/</c>; other commands are not checked.</summary>
    private static string? ScriptOf(string? command)
    {
        var first = command?.Trim().Split(' ', 2)[0];
        return first is not null && first.StartsWith("hooks/", StringComparison.Ordinal) ? first : null;
    }

    /// <summary>A prompt given as a file of the folder rather than as text.</summary>
    [GeneratedRegex(@"^[\w./-]+\.(md|txt)$")]
    private static partial Regex FilePath();
}
