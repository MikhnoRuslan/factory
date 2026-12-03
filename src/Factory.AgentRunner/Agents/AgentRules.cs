using Factory.Domain.Profiles;
using Factory.Workspace;

namespace Factory.AgentRunner.Agents;

/// <summary>
/// The project's agent rules for a session (ADR-0010). From the repository they are the worktree's <c>AGENTS.md</c>
/// (Claude reads <c>CLAUDE.md</c> itself). From the factory (T-036) <c>AGENTS.md</c> and <c>CLAUDE.md</c> are written
/// into the run folder, which is never committed: Claude appends that file to its system prompt, Codex gets it as
/// <c>AGENTS.override.md</c> for the session only.
/// </summary>
public static class AgentRules
{
    /// <summary>First line of an override the factory wrote, so a stale one left by a crash is replaced, never the project's own.</summary>
    public const string OverrideMarker = "<!-- Written by Dark Factory for one step; removed after it. -->";

    /// <summary>The rules file of the step's session, or null when the project has none.</summary>
    public static string? Prepare(StepContext context)
    {
        if (context.Files is null)
        {
            var rules = Path.Combine(context.Workspace.Path, ProjectFiles.AgentsMd);
            return File.Exists(rules) ? rules : null;
        }

        var parts = new[] { ProjectFiles.AgentsMd, ProjectFiles.ClaudeMd }
            .Select(context.Files.Tree.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!.Trim())
            .ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        var path = Path.Combine(context.Workspace.Path, WorkspaceManager.RunFolder, "rules", ProjectFiles.AgentsMd);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n\n", parts) + "\n");
        return path;
    }

    /// <summary>
    /// Writes Codex's override of the worktree's rules and returns its path. Refused: a link at that path (it would be
    /// written through), an override the repository tracks, and a file of the project's own there. A stale override
    /// of the factory's (its first line is <see cref="OverrideMarker"/>) is removed first; the new one is created
    /// exclusively, so nothing that appears in between is overwritten.
    /// </summary>
    public static async Task<string> WriteCodexOverrideAsync(string workDir, string rulesFile, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(workDir, WorkspaceManager.CodexRulesOverride);
        var info = new FileInfo(path);
        if (info.Exists || info.LinkTarget is not null || Directory.Exists(path))
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null || Directory.Exists(path)
                || File.ReadLines(path).FirstOrDefault() != OverrideMarker)
            {
                throw ProjectOwned();
            }

            File.Delete(path);
        }

        var tracked = await new GitRunner().TryRunAsync(
            workDir, ["ls-files", "--error-unmatch", "--", WorkspaceManager.CodexRulesOverride], cancellationToken);
        if (tracked.ExitCode == 0)
        {
            throw ProjectOwned();
        }

        var text = OverrideMarker + "\n\n" + await File.ReadAllTextAsync(rulesFile, cancellationToken);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(stream))
        {
            await writer.WriteAsync(text.AsMemory(), cancellationToken);
        }

        return path;
    }

    private static InvalidOperationException ProjectOwned() =>
        new($"'{WorkspaceManager.CodexRulesOverride}' belongs to the project; the factory does not replace it.");
}
