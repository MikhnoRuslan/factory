using System.Text;
using System.Text.Json;

namespace Factory.AgentRunner.Agents;

/// <summary>A file of a skill: bytes (scripts, images, text) and whether it runs as a program.</summary>
public sealed record SkillFile(byte[] Content, bool Executable = false)
{
    public static SkillFile FromText(string text, bool executable = false) => new(Encoding.UTF8.GetBytes(text), executable);

    public bool IsBinary => Domain.Profiles.ProjectFiles.IsBinary(Content);

    public string Text => Encoding.UTF8.GetString(Content);
}

/// <summary>A skill a step gets: its name and its files by relative path (at least <c>SKILL.md</c>).</summary>
public sealed record SkillPackage(string Name, IReadOnlyDictionary<string, SkillFile> Files)
{
    /// <summary>A skill of text files only (the factory's built-in ones).</summary>
    public SkillPackage(string name, IReadOnlyDictionary<string, string> texts)
        : this(name, texts.ToDictionary(t => t.Key, t => SkillFile.FromText(t.Value), StringComparer.Ordinal))
    {
    }

    /// <summary>The text of one of its files.</summary>
    public string Text(string path) => Files[path].Text;
}

/// <summary>
/// Loads a step's skills natively for its one session (ADR-0014, T-033 PoC). A skill is a folder: its scripts keep
/// their executable flag and refer to their folder through <c>${CLAUDE_SKILL_DIR}</c> (T-036):
/// <list type="bullet">
/// <item>Claude Code: a plugin named <c>factory</c> in the run folder, passed with <c>--plugin-dir</c>; its skills
/// are <c>factory:&lt;name&gt;</c> and exist only in that session.</item>
/// <item>Codex: <c>.agents/skills/factory-&lt;name&gt;/</c> in the task's worktree, the repository skill folder Codex
/// reads; removed after the session and never committed (the repository's exclude file lists it).</item>
/// </list>
/// Nothing is written through a link (junction, symlink): a linked folder could put a step's skills where another
/// worktree sees them.
/// </summary>
public static class StepSkills
{
    /// <summary>Codex's repository skill folder, relative to the worktree.</summary>
    public const string CodexFolder = ".agents/skills";

    /// <summary>Prefix of the factory's folders in <see cref="CodexFolder"/>; a project's own skills keep their names.</summary>
    public const string CodexPrefix = "factory-";

    /// <summary>Marks a skill folder the factory wrote: only such folders are replaced or removed.</summary>
    public const string OwnerMarker = ".factory-skill";

    /// <summary>Writes the Claude Code plugin with the step's skills and returns its folder.</summary>
    public static string WriteClaudePlugin(string workDir, IReadOnlyList<SkillPackage> skills)
    {
        var plugin = Path.Combine(workDir, Workspace.WorkspaceManager.RunFolder, "plugin");
        RequireNoLinks(workDir, plugin);
        if (Directory.Exists(plugin))
        {
            Directory.Delete(plugin, recursive: true);
        }

        var manifest = Path.Combine(plugin, ".claude-plugin", "plugin.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(manifest, JsonSerializer.Serialize(new { name = "factory", version = "1.0.0", description = "Dark Factory skills of this step" }));
        foreach (var skill in skills)
        {
            WriteSkill(Path.Combine(plugin, "skills", skill.Name), skill, expandSkillDir: false);
        }

        return plugin;
    }

    /// <summary>
    /// Writes the step's skills where Codex finds repository skills and adds each folder to <paramref name="written"/>
    /// as soon as it exists, so the caller removes what was written even when a later skill fails. A folder of the
    /// same name the factory did not write (the project's own) is refused, never replaced.
    /// </summary>
    public static void WriteCodexSkills(string workDir, IReadOnlyList<SkillPackage> skills, ICollection<string> written)
    {
        foreach (var skill in skills)
        {
            var folder = Path.Combine(workDir, CodexFolder, CodexPrefix + skill.Name);
            RequireNoLinks(workDir, folder);
            if (Directory.Exists(folder) || File.Exists(folder))
            {
                if (!File.Exists(Path.Combine(folder, OwnerMarker)))
                {
                    throw new InvalidOperationException($"'{CodexFolder}/{CodexPrefix}{skill.Name}' belongs to the project; the factory does not replace it.");
                }

                Directory.Delete(folder, recursive: true);
            }

            written.Add(folder);
            WriteSkill(folder, skill, expandSkillDir: true);
            File.WriteAllText(Path.Combine(folder, OwnerMarker), "Written by Dark Factory for one step; removed after it.\n");
        }
    }

    /// <summary>Same, returning the folders written.</summary>
    public static IReadOnlyList<string> WriteCodexSkills(string workDir, IReadOnlyList<SkillPackage> skills)
    {
        var written = new List<string>();
        WriteCodexSkills(workDir, skills, written);
        return written;
    }

    /// <summary>Removes the factory's Codex skill folders, and the skill folder itself when nothing else is in it.</summary>
    public static void RemoveCodexSkills(string workDir, IReadOnlyCollection<string> folders)
    {
        foreach (var folder in folders.Where(f => Directory.Exists(f) && File.Exists(Path.Combine(f, OwnerMarker))))
        {
            Directory.Delete(folder, recursive: true);
        }

        foreach (var parent in new[] { Path.Combine(workDir, CodexFolder), Path.Combine(workDir, ".agents") })
        {
            if (Directory.Exists(parent) && !IsLink(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
            }
        }
    }

    /// <summary>
    /// The user's own Codex skills (<c>~/.agents/skills</c>), which Codex always reads: the factory turns each of them
    /// off, as it keeps the user's Claude skills out with its own profile.
    /// </summary>
    public static IReadOnlyList<string> PersonalCodexSkills()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "skills");
        return Directory.Exists(root)
            ? [.. Directory.EnumerateFiles(root, "SKILL.md", SearchOption.AllDirectories).Select(Path.GetFullPath)]
            : [];
    }

    /// <summary>Claude Code sets this for a skill; Codex does not, so the factory writes the folder's path in its place.</summary>
    public const string SkillDirVariable = "${CLAUDE_SKILL_DIR}";

    /// <param name="expandSkillDir">Replace <see cref="SkillDirVariable"/> in text files with the folder's absolute path.</param>
    private static void WriteSkill(string folder, SkillPackage skill, bool expandSkillDir)
    {
        var root = Path.GetFullPath(folder);
        foreach (var (relative, file) in skill.Files)
        {
            var path = Path.GetFullPath(Path.Combine(folder, relative));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Skill file '{relative}' of '{skill.Name}' is outside its folder.", nameof(skill));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var content = expandSkillDir && !file.IsBinary && file.Text.Contains(SkillDirVariable, StringComparison.Ordinal)
                ? Encoding.UTF8.GetBytes(file.Text.Replace(SkillDirVariable, root.Replace('\\', '/'), StringComparison.Ordinal))
                : file.Content;
            File.WriteAllBytes(path, content);
            if (file.Executable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
    }


    /// <summary>Refuses a target when any existing folder between the worktree and it is a link.</summary>
    private static void RequireNoLinks(string workDir, string target)
    {
        var root = Path.GetFullPath(workDir).TrimEnd(Path.DirectorySeparatorChar);
        for (var current = Path.GetFullPath(target); current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (IsLink(current))
            {
                throw new InvalidOperationException($"'{Path.GetRelativePath(root, current)}' is a link; the factory does not write skills through it.");
            }
        }
    }

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
