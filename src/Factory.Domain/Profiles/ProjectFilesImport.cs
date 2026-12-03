using System.IO.Compression;
using System.Security.Cryptography;

namespace Factory.Domain.Profiles;

/// <summary>A file as an archive or a folder gives it: its path there, bytes and executable flag (when it has one).</summary>
public sealed record ImportEntry(string Path, byte[] Content, bool Executable = false);

/// <summary>What an import would store: the new version's files, what is wrong with them, and the change from the current version.</summary>
public sealed record ProjectFilesImportResult(ProjectFileTree Tree, IReadOnlyList<ProjectFileIssue> Issues, IReadOnlyList<ProjectFileChange> Changes)
{
    public bool IsValid => Issues.All(i => !i.Blocking);

    /// <summary>
    /// What the import would store, as a hash: an apply that carries the preview's digest is refused when the source
    /// gave other files meanwhile (a folder on the server changed between the preview and the apply).
    /// </summary>
    public string Digest => ProjectFilesImport.Digest(Tree);
}

/// <summary>A folder import met a symbolic link or junction on the way to its files: nothing is read through one.</summary>
public sealed class ImportLinkException(string path) : IOException($"'{path}' is a link; the import does not follow links.")
{
    public string Path { get; } = path;
}

/// <summary>
/// Import of a project's files into the factory (T-036): a zip archive or a folder on the server. Taken are
/// <c>.factory/</c> (skills, prompts, hooks, <c>memory.md</c>; not <c>factory.yaml</c>, which is the profile),
/// <c>.claude/skills/*</c> (stored as <c>.factory/skills/*</c>, where the profile points), <c>CLAUDE.md</c> (at the root
/// or in <c>.claude/</c>) and <c>AGENTS.md</c> from the root. Everything else is left out.
/// </summary>
public static class ProjectFilesImport
{
    /// <summary>
    /// The most entries an archive or a folder may hold, and their bytes (twice what a version stores), counted while
    /// reading: what is left out (other folders, <c>factory.yaml</c>) still has to fit, so a bomb stops early.
    /// </summary>
    public const int MaxEntries = 2 * ProjectFiles.MaxFiles;

    private const string ClaudeSkills = ".claude/skills/";

    private const string ClaudeFolderRules = ".claude/" + ProjectFiles.ClaudeMd;

    public static ProjectFilesImportResult Import(IEnumerable<ImportEntry> entries, ProjectFileTree current)
    {
        var (tree, issues) = Select(entries);
        issues.AddRange(ProjectFiles.Check(tree));
        var secrets = issues.Where(i => i.Code == ProjectFiles.SecretFound && i.Path is not null).Select(i => i.Path!).ToHashSet(StringComparer.Ordinal);
        var changes = ProjectFiles.Diff(current, tree).Select(c => secrets.Contains(c.Path) ? c with { Diff = null } : c).ToList();
        return new ProjectFilesImportResult(tree, issues, changes);
    }

    /// <summary>A hash of the files a version holds: paths, executable flags and bytes, in path order.</summary>
    public static string Digest(ProjectFileTree tree)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in tree.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"{file.Path}\0{(file.Executable ? 1 : 0)}\0{file.Content.Length}\0"));
            hash.AppendData(file.Content);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The entries the factory keeps, under their stored paths and normalized.</summary>
    public static (ProjectFileTree Tree, List<ProjectFileIssue> Issues) Select(IEnumerable<ImportEntry> entries)
    {
        var issues = new List<ProjectFileIssue>();
        var normalized = new List<ImportEntry>();
        foreach (var entry in entries)
        {
            if (ProjectFiles.NormalizePath(entry.Path) is { } path)
            {
                normalized.Add(entry with { Path = path });
            }
            else
            {
                issues.Add(new(entry.Path, ProjectFiles.PathInvalid, true));
            }
        }

        normalized = StripWrapper(normalized);
        var files = new Dictionary<string, ProjectFile>(StringComparer.Ordinal);
        var fromFactory = normalized.Where(e => e.Path.StartsWith(ProjectFiles.FactoryFolder, StringComparison.Ordinal)).ToList();
        foreach (var entry in normalized)
        {
            var stored = StoredPath(entry.Path);
            if (entry.Path == ProjectFiles.FactoryFolder + "factory.yaml")
            {
                issues.Add(new(entry.Path, ProjectFiles.ProfileSkipped, false));
                continue;
            }

            if (stored is null)
            {
                continue;
            }

            if (entry.Path.StartsWith(ClaudeSkills, StringComparison.Ordinal))
            {
                // A skill of the same name in .factory/ wins; the two are not merged file by file.
                var folder = ProjectFiles.FactoryFolder + "skills/" + entry.Path[ClaudeSkills.Length..].Split('/')[0] + "/";
                if (fromFactory.Any(e => e.Path.StartsWith(folder, StringComparison.Ordinal)))
                {
                    if (!issues.Any(i => i.Code == ProjectFiles.SkillConflict && i.Path == folder.TrimEnd('/')))
                    {
                        issues.Add(new(folder.TrimEnd('/'), ProjectFiles.SkillConflict, false));
                    }

                    continue;
                }
            }

            if (entry.Path == ClaudeFolderRules && normalized.Any(e => e.Path == ProjectFiles.ClaudeMd))
            {
                issues.Add(new(entry.Path, ProjectFiles.RulesDuplicate, false));
                continue;
            }

            files[stored] = ProjectFiles.Normalize(new ProjectFile(stored, entry.Content, entry.Executable));
        }

        return (new ProjectFileTree(files.Values), issues);
    }

    /// <summary>Where an entry is stored, or null when the factory does not keep it.</summary>
    private static string? StoredPath(string path)
    {
        if (path.StartsWith(ClaudeSkills, StringComparison.Ordinal) && path.Count(c => c == '/') >= 3)
        {
            return ProjectFiles.FactoryFolder + "skills/" + path[ClaudeSkills.Length..];
        }

        if (path == ClaudeFolderRules)
        {
            return ProjectFiles.ClaudeMd;
        }

        return ProjectFiles.IsStoredPath(path) ? path : null;
    }

    /// <summary>
    /// An archive of a repository usually has one top folder (<c>orders-api/.factory/…</c>): when nothing is at the
    /// root and everything shares one folder, that folder is the root.
    /// </summary>
    private static List<ImportEntry> StripWrapper(List<ImportEntry> entries)
    {
        static bool AtRoot(string path) =>
            path.StartsWith(ProjectFiles.FactoryFolder, StringComparison.Ordinal) || path.StartsWith(".claude/", StringComparison.Ordinal)
            || path is ProjectFiles.AgentsMd or ProjectFiles.ClaudeMd;

        if (entries.Count == 0 || entries.Any(e => AtRoot(e.Path)) || entries.Any(e => !e.Path.Contains('/', StringComparison.Ordinal)))
        {
            return entries;
        }

        var top = entries.Select(e => e.Path.Split('/')[0]).Distinct(StringComparer.Ordinal).ToList();
        return top.Count == 1 ? [.. entries.Select(e => e with { Path = e.Path[(top[0].Length + 1)..] })] : entries;
    }

    /// <summary>
    /// The files of a zip archive. The executable flag is read from the Unix mode, when the archive has one. Reading
    /// stops past twice the version limit, so a zip bomb fails instead of filling memory.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a zip archive, or too large.</exception>
    public static IReadOnlyList<ImportEntry> FromZip(Stream zip)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaxEntries)
        {
            throw new InvalidDataException("The archive holds more files than the factory stores.");
        }

        var entries = new List<ImportEntry>();
        long total = 0;
        var chunk = new byte[81920];
        foreach (var entry in archive.Entries.Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\')))
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            int read;
            while ((read = stream.Read(chunk)) > 0)
            {
                total += read;
                if (total > 2 * ProjectFiles.MaxBytes)
                {
                    throw new InvalidDataException("The archive is larger than the factory stores.");
                }

                buffer.Write(chunk, 0, read);
            }

            var unixMode = (entry.ExternalAttributes >> 16) & 0x1FF;
            entries.Add(new ImportEntry(entry.FullName, buffer.ToArray(), (unixMode & 0x49) != 0));
        }

        return entries;
    }

    /// <summary>A zip archive of a version, with each file's Unix mode (executable or not).</summary>
    public static byte[] ToZip(ProjectFileTree tree)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in tree.Files)
            {
                var entry = archive.CreateEntry(file.Path, CompressionLevel.Optimal);
                entry.ExternalAttributes = (file.Executable ? 0x81ED : 0x81A4) << 16; // regular file, 0755 or 0644
                using var stream = entry.Open();
                stream.Write(file.Content);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// The files the factory keeps from a folder on the server: a checkout's root, or one of the folders taken from it
    /// (<c>.factory</c>, <c>.claude</c> or <c>.claude/skills</c>), which is read as if it sat at its place in a
    /// checkout. Links refuse the import: it must not read files from outside the folder.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static IReadOnlyList<ImportEntry> FromDirectory(string root)
    {
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(root);
        }

        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        RefuseLinks(root, root);
        var prefix = FolderPrefix(root);

        var entries = new List<ImportEntry>();
        long total = 0;
        void Add(string path)
        {
            RefuseLinks(root, path);
            if (entries.Count >= MaxEntries)
            {
                throw new InvalidDataException("The folder holds more files than the factory stores.");
            }

            var info = new FileInfo(path);
            total += info.Length;
            if (total > 2 * ProjectFiles.MaxBytes)
            {
                throw new InvalidDataException("The folder is larger than the factory stores.");
            }

            var executable = !OperatingSystem.IsWindows() && (info.UnixFileMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            entries.Add(new ImportEntry(prefix + Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllBytes(path), executable));
        }

        if (prefix is ".factory/" or ".claude/skills/")
        {
            Walk(root);
            return entries;
        }

        // A checkout's root takes its folders and rule files; .claude itself takes its skills and its CLAUDE.md.
        var folders = prefix.Length == 0 ? new[] { ".factory", Path.Combine(".claude", "skills") } : ["skills"];
        var rules = prefix.Length == 0
            ? new[] { ProjectFiles.AgentsMd, ProjectFiles.ClaudeMd, Path.Combine(".claude", ProjectFiles.ClaudeMd) }
            : [ProjectFiles.ClaudeMd];
        foreach (var folder in folders)
        {
            var full = Path.Combine(root, folder);
            if (Directory.Exists(full))
            {
                RefuseLinks(root, full);
                Walk(full);
            }
        }

        foreach (var file in rules)
        {
            var full = Path.Combine(root, file);
            if (File.Exists(full))
            {
                Add(full);
            }
        }

        return entries;

        // Walked by hand, not enumerated recursively: a link anywhere inside the taken folders refuses the import
        // instead of being skipped silently or followed.
        void Walk(string folder)
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new ImportLinkException(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'));
                }

                if (entry is DirectoryInfo directory)
                {
                    Walk(directory.FullName);
                }
                else if (!entry.Attributes.HasFlag(FileAttributes.System))
                {
                    Add(entry.FullName);
                }
            }
        }
    }

    /// <summary>
    /// Where a folder sits in a checkout, told by its name: <c>.factory/</c>, <c>.claude/</c>, <c>.claude/skills/</c>, or
    /// the root (empty). A folder with <c>.git</c> is a checkout's root whatever its name.
    /// </summary>
    private static string FolderPrefix(string root)
    {
        if (Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")))
        {
            return "";
        }

        var name = Path.GetFileName(root);
        if (string.Equals(name, ".factory", StringComparison.OrdinalIgnoreCase))
        {
            return ".factory/";
        }

        if (string.Equals(name, ".claude", StringComparison.OrdinalIgnoreCase))
        {
            return ".claude/";
        }

        var parent = Path.GetFileName(Path.GetDirectoryName(root) ?? "");
        return string.Equals(name, "skills", StringComparison.OrdinalIgnoreCase) && string.Equals(parent, ".claude", StringComparison.OrdinalIgnoreCase)
            ? ".claude/skills/"
            : "";
    }

    /// <summary>Refuses a path when it, or any folder from <paramref name="root"/> down to it, is a link or junction.</summary>
    private static void RefuseLinks(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var top = Path.GetFullPath(root);
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new ImportLinkException(current == top ? "." : Path.GetRelativePath(top, current).Replace('\\', '/'));
            }

            if (string.Equals(current.TrimEnd(Path.DirectorySeparatorChar), top.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
    }

}
