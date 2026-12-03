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

    /// <summary>Writes Codex's override of the worktree's rules and returns its path; a file the project keeps there is refused.</summary>
    public static string WriteCodexOverride(string workDir, string rulesFile)
    {
        var path = Path.Combine(workDir, WorkspaceManager.CodexRulesOverride);
        if (File.Exists(path) && File.ReadLines(path).FirstOrDefault() != OverrideMarker)
        {
            throw new InvalidOperationException($"'{WorkspaceManager.CodexRulesOverride}' belongs to the project; the factory does not replace it.");
        }

        File.WriteAllText(path, OverrideMarker + "\n\n" + File.ReadAllText(rulesFile));
        return path;
    }
}
