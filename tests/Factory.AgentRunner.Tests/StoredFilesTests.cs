using Factory.AgentRunner.Agents;
using Factory.AgentRunner.Steps;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Workspace;

namespace Factory.AgentRunner.Tests;

/// <summary>A project's files stored in the factory (T-036) as a step's session sees them: skills, rules, prompts.</summary>
public sealed class StoredFilesTests : IDisposable
{
    private const string Skill = "---\nname: review\ndescription: How we review.\n---\nRun `bash ${CLAUDE_SKILL_DIR}/scripts/check.sh`.\n";

    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "factory-stored-" + Guid.NewGuid().ToString("N")[..8]);

    public StoredFilesTests() => Directory.CreateDirectory(_workDir);

    public void Dispose() => Directory.Delete(_workDir, recursive: true);

    private static readonly ProjectFileTree Files = new(
    [
        ProjectFile.FromText(".factory/skills/review/SKILL.md", Skill),
        ProjectFile.FromText(".factory/skills/review/scripts/check.sh", "echo \"${CLAUDE_SKILL_DIR}\"\n", executable: true),
        new ProjectFile(".factory/skills/review/logo.png", [0x89, 0x50, 0x00, 0x24, 0x7B], false),
        ProjectFile.FromText(".factory/skills/notes.md", "Short notes."),
        ProjectFile.FromText(".factory/prompts/release_notes.md", "Mention the ticket."),
        ProjectFile.FromText("AGENTS.md", "Agent rules."),
        ProjectFile.FromText("CLAUDE.md", "Claude rules."),
    ]);

    private StepContext Context(ProjectFileTree? files)
    {
        var profile = ProfileLoader.Defaults().Profile! with
        {
            Skills =
            [
                new SkillBinding { Path = "skills/review", Steps = ["release_notes"] },
                new SkillBinding { Path = "skills/notes.md", Steps = ["release_notes"] },
            ],
        };
        return new StepContext(
            new ClaimedStep(1, 1, 1, StepRef.ReleaseNotes, 1, 1, 1, null, null),
            new FactoryTask
            {
                Id = 1,
                ProjectId = 1,
                Source = TaskSource.Manual,
                Title = "t",
                Description = "d",
                Status = FactoryTaskStatus.Running,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            new Project(1, "p", "#000000", Scm.GitHub, "https://example.com/p.git", "main", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            profile,
            new TaskWorkspace(1, 1, _workDir, "factory/1", new string('0', 40)),
            files is null ? null : new StoredFiles(3, files));
    }

    [Fact]
    public void Stored_skill_folder_loads_whole_with_scripts_and_binary_files()
    {
        var skills = StepContracts.Skills(Context(Files));

        var review = skills.Single(s => s.Name == "review");
        Assert.Equal(["SKILL.md", "logo.png", "scripts/check.sh"], review.Files.Keys.Order(StringComparer.Ordinal));
        Assert.True(review.Files["scripts/check.sh"].Executable);
        Assert.Equal([0x89, 0x50, 0x00, 0x24, 0x7B], review.Files["logo.png"].Content);
        Assert.StartsWith("---\nname: review\ndescription: \"How we review.\"", review.Text("SKILL.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Repository_files_are_not_used_when_the_project_reads_from_the_factory()
    {
        var folder = Path.Combine(_workDir, ".factory", "skills", "review");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: review\ndescription: From the repository.\n---\n");

        Assert.Contains(StepContracts.Skills(Context(null)), s => s.Name == "review" && s.Text("SKILL.md").Contains("From the repository", StringComparison.Ordinal));
        Assert.DoesNotContain(StepContracts.Skills(Context(ProjectFileTree.Empty)), s => s.Name == "review");
    }

    [Fact]
    public void Codex_gets_the_skill_folder_path_where_claude_gets_the_variable()
    {
        var review = StepContracts.Skills(Context(Files)).Single(s => s.Name == "review");

        var plugin = StepSkills.WriteClaudePlugin(_workDir, [review]);
        var folders = StepSkills.WriteCodexSkills(_workDir, [review]);

        Assert.Contains(StepSkills.SkillDirVariable, File.ReadAllText(Path.Combine(plugin, "skills", "review", "SKILL.md")), StringComparison.Ordinal);
        var codex = Path.GetFullPath(folders[0]).Replace('\\', '/');
        Assert.Contains($"bash {codex}/scripts/check.sh", File.ReadAllText(Path.Combine(folders[0], "SKILL.md")), StringComparison.Ordinal);
        Assert.Equal($"echo \"{codex}\"\n", File.ReadAllText(Path.Combine(folders[0], "scripts", "check.sh")));

        // Binary files are copied byte for byte, even when they happen to contain the variable's first bytes.
        Assert.Equal([0x89, 0x50, 0x00, 0x24, 0x7B], File.ReadAllBytes(Path.Combine(folders[0], "logo.png")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(Path.Combine(folders[0], "scripts", "check.sh")).HasFlag(UnixFileMode.UserExecute));
        }

        StepSkills.RemoveCodexSkills(_workDir, folders);
    }

    [Fact]
    public async Task Stored_rules_go_to_the_run_folder_and_codex_gets_them_as_an_override_it_removes()
    {
        var rules = AgentRules.Prepare(Context(Files))!;

        Assert.StartsWith(Path.Combine(_workDir, WorkspaceManager.RunFolder), rules, StringComparison.Ordinal);
        Assert.Equal("Agent rules.\n\nClaude rules.\n", File.ReadAllText(rules));
        Assert.Null(AgentRules.Prepare(Context(ProjectFileTree.Empty)));

        var written = await AgentRules.WriteCodexOverrideAsync(_workDir, rules, TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(_workDir, WorkspaceManager.CodexRulesOverride), written);
        Assert.Contains("Agent rules.", File.ReadAllText(written), StringComparison.Ordinal);

        // A stale override of the factory's is replaced; the project's own is never touched.
        await AgentRules.WriteCodexOverrideAsync(_workDir, rules, TestContext.Current.CancellationToken);
        File.WriteAllText(written, "the project's");
        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentRules.WriteCodexOverrideAsync(_workDir, rules, TestContext.Current.CancellationToken));
        Assert.Equal("the project's", File.ReadAllText(written));
    }

    [Fact]
    public void Repository_rules_are_the_worktrees_agents_md()
    {
        Assert.Null(AgentRules.Prepare(Context(null)));
        File.WriteAllText(Path.Combine(_workDir, "AGENTS.md"), "repo rules");

        Assert.Equal(Path.Combine(_workDir, "AGENTS.md"), AgentRules.Prepare(Context(null)));
    }
}
