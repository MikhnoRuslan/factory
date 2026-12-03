using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Domain.Profiles;

/// <summary>
/// Where a project's profile files (skills, prompts, hooks) and agent rules come from (ADR-0009, T-036). The two never
/// merge: a step reads all of them from the repository's worktree or all of them from the factory's stored version.
/// </summary>
public enum FilesSource
{
    /// <summary><c>.factory/</c>, <c>AGENTS.md</c> and <c>CLAUDE.md</c> in the task's worktree.</summary>
    Repo,

    /// <summary>The project's latest file version in Factory DB, for projects that keep these files out of git.</summary>
    Factory,
}

/// <summary>How a stored file version was made.</summary>
public enum FilesOrigin
{
    /// <summary>A zip archive or a folder on the server.</summary>
    Import,

    /// <summary>A file added, changed or removed in the settings screen.</summary>
    Ui,
}

/// <summary>A stored file: its path from the repository root, its bytes and whether it runs as a program.</summary>
public sealed record ProjectFile(string Path, byte[] Content, bool Executable)
{
    public bool IsBinary => ProjectFiles.IsBinary(Content);

    public string Text() => Encoding.UTF8.GetString(Content);

    public static ProjectFile FromText(string path, string text, bool executable = false) =>
        new(path, Encoding.UTF8.GetBytes(text), executable);
}

/// <summary>One immutable version of a project's stored files.</summary>
public sealed record ProjectFilesVersion(long ProjectId, int Version, FilesOrigin Origin, int FileCount, long Bytes, DateTimeOffset CreatedAt);

/// <summary>
/// A problem found in stored files, as a code the UI renders. <see cref="Blocking"/> ones keep a version from being
/// saved; the others are warnings shown next to the file.
/// </summary>
public sealed record ProjectFileIssue(string Path, string Code, bool Blocking, IReadOnlyDictionary<string, object>? Params = null, int? Line = null);

public enum FileChangeKind
{
    Added,
    Removed,
    Modified,
}

/// <summary>A file that differs between two versions; <see cref="Diff"/> is a unified diff for text files.</summary>
public sealed record ProjectFileChange(string Path, FileChangeKind Change, string? Diff);

/// <summary>The files of one version by path, in path order.</summary>
public sealed class ProjectFileTree
{
    public static readonly ProjectFileTree Empty = new([]);

    private readonly SortedDictionary<string, ProjectFile> _files = new(StringComparer.Ordinal);

    public ProjectFileTree(IEnumerable<ProjectFile> files)
    {
        foreach (var file in files)
        {
            _files[file.Path] = file;
        }
    }

    public IReadOnlyCollection<ProjectFile> Files => _files.Values;

    public int Count => _files.Count;

    public long Bytes => _files.Values.Sum(f => (long)f.Content.Length);

    public ProjectFile? Get(string path) => _files.GetValueOrDefault(path);

    /// <summary>The text of a file, or null when there is none or it is binary.</summary>
    public string? Text(string path) => Get(path) is { IsBinary: false } file ? file.Text() : null;

    /// <summary>The files under <paramref name="folder"/>, by path relative to it.</summary>
    public IReadOnlyDictionary<string, ProjectFile> Folder(string folder)
    {
        var prefix = folder.TrimEnd('/') + "/";
        return _files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(f => f.Key[prefix.Length..], f => f.Value, StringComparer.Ordinal);
    }

    public bool HasFolder(string folder)
    {
        var prefix = folder.TrimEnd('/') + "/";
        return _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
    }

    public ProjectFileTree With(ProjectFile file) => new(_files.Values.Where(f => f.Path != file.Path).Append(file));

    /// <summary>Without a file, or without every file of a folder.</summary>
    public ProjectFileTree Without(string path)
    {
        var prefix = path.TrimEnd('/') + "/";
        return new(_files.Values.Where(f => f.Path != path && !f.Path.StartsWith(prefix, StringComparison.Ordinal)));
    }

    /// <summary>Skill folders: folders under <c>.factory/</c> with a <c>SKILL.md</c>, in path order.</summary>
    public IReadOnlyList<string> SkillFolders =>
        [.. _files.Keys
            .Where(k => k.StartsWith(ProjectFiles.FactoryFolder, StringComparison.Ordinal) && k.EndsWith("/" + ProjectFiles.SkillFile, StringComparison.Ordinal))
            .Select(k => k[..^(ProjectFiles.SkillFile.Length + 1)])];
}

/// <summary>
/// Rules for the files the factory stores for a project (T-036): which paths are kept, how scripts are normalized, what
/// is checked in a skill, and how two versions compare.
/// </summary>
public static partial class ProjectFiles
{
    public const string FactoryFolder = ".factory/";
    public const string AgentsMd = "AGENTS.md";
    public const string ClaudeMd = "CLAUDE.md";
    public const string SkillFile = "SKILL.md";

    /// <summary>Limits of one skill (a skill is loaded whole into every session of its steps).</summary>
    public const int MaxSkillFiles = 200;

    public const long MaxSkillBytes = 1024 * 1024;

    /// <summary>Limits of one version.</summary>
    public const int MaxFiles = 2000;

    public const long MaxBytes = 20L * 1024 * 1024;

    // Issue codes, shared with the UI (FileIssueCode in api/types.ts).
    public const string PathInvalid = "path_invalid";
    public const string ProfileSkipped = "profile_skipped";
    public const string SkillConflict = "skill_conflict";
    public const string RulesDuplicate = "rules_duplicate";
    public const string FrontMatterMissing = "skill_front_matter";
    public const string NameMissing = "skill_name_missing";
    public const string DescriptionMissing = "skill_description_missing";
    public const string AllowedTools = "skill_allowed_tools";
    public const string LinkOutside = "skill_link_outside";
    public const string LinkMissing = "skill_link_missing";
    public const string HardPath = "skill_hard_path";
    public const string Arguments = "skill_arguments";
    public const string SkillTooManyFiles = "skill_too_many_files";
    public const string SkillTooLarge = "skill_too_large";
    public const string TooLarge = "files_too_large";
    public const string PathCollision = "path_collision";
    public const string SecretFound = ProfileErrorCodes.SecretFound;

    /// <summary>
    /// A path as stored: forward slashes, relative to the repository root, no <c>.</c> or <c>..</c> parts. Null when it
    /// cannot be one (absolute, leaves the root, empty).
    /// </summary>
    public static string? NormalizePath(string raw)
    {
        var path = raw.Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        if (path.Length == 0 || path.StartsWith('/') || path.Contains(':', StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return null;
        }

        var parts = path.Split('/');
        return parts.Any(p => p is "" or "." or ".." || p.Any(char.IsControl)) ? null : path;
    }

    /// <summary>
    /// Paths the factory keeps: <c>.factory/</c> except <c>factory.yaml</c> (the profile has its own versions), and the
    /// agent rules files at the root.
    /// </summary>
    public static bool IsStoredPath(string path) =>
        path is AgentsMd or ClaudeMd
        || (path.StartsWith(FactoryFolder, StringComparison.Ordinal) && path != FactoryFolder + FactoryFolderProfile && path.Length > FactoryFolder.Length);

    private const string FactoryFolderProfile = "factory.yaml";

    /// <summary>A file with a NUL byte or that is not UTF-8 is binary: shown, never edited as text.</summary>
    public static bool IsBinary(byte[] content)
    {
        if (content.AsSpan(0, Math.Min(content.Length, 8000)).Contains((byte)0))
        {
            return true;
        }

        try
        {
            _ = Strict.GetString(content);
            return false;
        }
        catch (DecoderFallbackException)
        {
            return true;
        }
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>A script: <c>.sh</c>/<c>.bash</c> or a text file that starts with a shebang.</summary>
    public static bool IsScript(string path, byte[] content) =>
        path.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".bash", StringComparison.OrdinalIgnoreCase)
        || (content.Length > 2 && content[0] == (byte)'#' && content[1] == (byte)'!');

    /// <summary>
    /// Scripts run on the server whatever the machine the files came from: they get the executable flag (a zip made on
    /// Windows loses it) and LF line ends (<c>\r</c> breaks bash).
    /// </summary>
    public static ProjectFile Normalize(ProjectFile file)
    {
        if (!IsScript(file.Path, file.Content) || file.IsBinary)
        {
            return file;
        }

        var text = file.Text();
        return new ProjectFile(file.Path, text.Contains('\r', StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")) : file.Content, true);
    }

    /// <summary>The name of a skill: its folder's name.</summary>
    public static string SkillName(string folder) => folder.TrimEnd('/').Split('/')[^1];

    /// <summary>The profile's path of a skill (<c>skills/review</c>): relative to <c>.factory/</c>.</summary>
    public static string ProfilePath(string folder) => folder.StartsWith(FactoryFolder, StringComparison.Ordinal) ? folder[FactoryFolder.Length..] : folder;

    /// <summary>The top-level keys of a <c>SKILL.md</c> front matter, or null when it has none.</summary>
    public static IReadOnlyDictionary<string, string>? FrontMatter(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < 2 || lines[0].Trim() != "---")
        {
            return null;
        }

        var end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
        if (end < 0)
        {
            return null;
        }

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines[1..end])
        {
            if (FrontMatterKey().Match(line) is { Success: true } match)
            {
                keys[match.Groups["key"].Value] = match.Groups["value"].Value.Trim().Trim('"', '\'');
            }
        }

        return keys;
    }

    /// <summary>Every check of a version: skills, secrets in text files, limits.</summary>
    public static IReadOnlyList<ProjectFileIssue> Check(ProjectFileTree tree)
    {
        var issues = new List<ProjectFileIssue>();
        foreach (var folder in tree.SkillFolders)
        {
            issues.AddRange(CheckSkill(tree, folder));
        }

        foreach (var file in tree.Files.Where(f => !f.IsBinary))
        {
            issues.AddRange(SecretScanner.ScanFile(file.Path, file.Text())
                .Select(e => new ProjectFileIssue(file.Path, SecretFound, true, e.Params, e.Line)));
        }

        if (tree.Count > MaxFiles || tree.Bytes > MaxBytes)
        {
            issues.Add(new("", TooLarge, true, new Dictionary<string, object> { ["files"] = MaxFiles, ["bytes"] = MaxBytes }));
        }

        issues.AddRange(Collisions(tree));
        return issues;
    }

    /// <summary>
    /// Paths that cannot be laid out together on disk: a file where another file needs a folder (<c>a</c> and
    /// <c>a/b</c>), or two paths that differ only in case (one file on Windows and macOS).
    /// </summary>
    public static IEnumerable<ProjectFileIssue> Collisions(ProjectFileTree tree)
    {
        var paths = tree.Files.Select(f => f.Path).Order(StringComparer.Ordinal).ToList();
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                folders.TryAdd(string.Join('/', parts[..i]), path);
            }
        }

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (folders.TryGetValue(path, out var inside))
            {
                yield return new ProjectFileIssue(path, PathCollision, true, new Dictionary<string, object> { ["other"] = inside });
            }
            else if (!seen.TryAdd(path, path))
            {
                yield return new ProjectFileIssue(path, PathCollision, true, new Dictionary<string, object> { ["other"] = seen[path] });
            }
        }

        // Folders that differ only in case (a/x and A/y) are one folder on such a disk too.
        var folderCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                var folder = string.Join('/', parts[..i]);
                if (folderCase.TryGetValue(folder, out var first) && !string.Equals(first, folder, StringComparison.Ordinal))
                {
                    yield return new ProjectFileIssue(path, PathCollision, true, new Dictionary<string, object> { ["other"] = first });
                    break;
                }

                folderCase.TryAdd(folder, folder);
            }
        }
    }


    /// <summary>
    /// A skill is a folder that is laid out anywhere (a Claude plugin, Codex's skill folder): its links stay inside it,
    /// its scripts are called through <c>${CLAUDE_SKILL_DIR}</c>, and its front matter names and describes it.
    /// </summary>
    public static IReadOnlyList<ProjectFileIssue> CheckSkill(ProjectFileTree tree, string folder)
    {
        var issues = new List<ProjectFileIssue>();
        var files = tree.Folder(folder);
        var main = $"{folder}/{SkillFile}";
        var front = FrontMatter(tree.Text(main) ?? "");
        if (front is null)
        {
            issues.Add(new(main, FrontMatterMissing, true));
        }
        else
        {
            if (!front.TryGetValue("name", out var name) || name.Length == 0)
            {
                issues.Add(new(main, NameMissing, false));
            }

            if (!front.TryGetValue("description", out var description) || description.Length == 0)
            {
                issues.Add(new(main, DescriptionMissing, true));
            }

            if (front.ContainsKey("allowed-tools"))
            {
                issues.Add(new(main, AllowedTools, false));
            }
        }

        if (files.Count > MaxSkillFiles)
        {
            issues.Add(new(folder, SkillTooManyFiles, true, new Dictionary<string, object> { ["max"] = MaxSkillFiles }));
        }

        if (files.Values.Sum(f => (long)f.Content.Length) > MaxSkillBytes)
        {
            issues.Add(new(folder, SkillTooLarge, true, new Dictionary<string, object> { ["max"] = MaxSkillBytes }));
        }

        foreach (var (relative, file) in files.Where(f => !f.Value.IsBinary))
        {
            var lines = file.Text().ReplaceLineEndings("\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Contains(".claude/skills/", StringComparison.Ordinal))
                {
                    issues.Add(new(file.Path, HardPath, false, null, i + 1));
                }

                if (relative == SkillFile && line.Contains("$ARGUMENTS", StringComparison.Ordinal))
                {
                    issues.Add(new(file.Path, Arguments, false, null, i + 1));
                }

                if (!relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (Match link in MarkdownLink().Matches(line))
                {
                    if (LinkIssue(files, relative, link.Groups["target"].Value) is { } code)
                    {
                        issues.Add(new(file.Path, code, code == LinkOutside, new Dictionary<string, object> { ["link"] = link.Groups["target"].Value }, i + 1));
                    }
                }
            }
        }

        return issues;
    }

    /// <summary>What is wrong with a relative link of a skill file, or null when it is fine or not relative.</summary>
    private static string? LinkIssue(IReadOnlyDictionary<string, ProjectFile> files, string from, string target)
    {
        if (target.Length == 0 || target.StartsWith('#') || target.StartsWith('/') || target.Contains("://", StringComparison.Ordinal)
            || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || target.Contains('$', StringComparison.Ordinal))
        {
            return null;
        }

        var path = target.Split('#', '?')[0];
        if (path.Length == 0)
        {
            return null;
        }

        var parts = new List<string>(from.Split('/')[..^1]);
        foreach (var part in Uri.UnescapeDataString(path).Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    return LinkOutside;
                }

                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                parts.Add(part);
            }
        }

        var resolved = string.Join('/', parts);
        return files.ContainsKey(resolved) || files.Keys.Any(k => k.StartsWith(resolved + "/", StringComparison.Ordinal)) ? null : LinkMissing;
    }

    /// <summary>Files that differ between two versions, in path order; text files carry a unified diff.</summary>
    public static IReadOnlyList<ProjectFileChange> Diff(ProjectFileTree before, ProjectFileTree after)
    {
        var changes = new List<ProjectFileChange>();
        var paths = before.Files.Select(f => f.Path).Union(after.Files.Select(f => f.Path)).Order(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var a = before.Get(path);
            var b = after.Get(path);
            if (a is not null && b is not null && a.Executable == b.Executable && a.Content.AsSpan().SequenceEqual(b.Content))
            {
                continue;
            }

            var kind = a is null ? FileChangeKind.Added : b is null ? FileChangeKind.Removed : FileChangeKind.Modified;
            changes.Add(new ProjectFileChange(path, kind, TextDiff(a, b)));
        }

        return changes;
    }

    /// <summary>Larger texts are listed without a diff: the line comparison is quadratic.</summary>
    private const long MaxDiffCells = 4_000_000;

    private static string? TextDiff(ProjectFile? before, ProjectFile? after)
    {
        if (before is { IsBinary: true } || after is { IsBinary: true })
        {
            return null;
        }

        var a = before is null ? [] : Lines(before.Text());
        var b = after is null ? [] : Lines(after.Text());
        return (long)(a.Length + 1) * (b.Length + 1) > MaxDiffCells ? null : ProfileDiff.Unified(a, b, "before", "after");
    }

    private static string[] Lines(string text)
    {
        var normalized = text.ReplaceLineEndings("\n");
        return normalized.Length == 0 ? [] : normalized.TrimEnd('\n').Split('\n');
    }

    [GeneratedRegex(@"^(?<key>[A-Za-z][\w-]*):(?<value>.*)$")]
    private static partial Regex FrontMatterKey();

    [GeneratedRegex(@"\]\((?<target>[^)\s]+)(\s+""[^""]*"")?\)")]
    private static partial Regex MarkdownLink();
}
