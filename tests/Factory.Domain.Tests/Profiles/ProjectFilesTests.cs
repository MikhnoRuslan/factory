using System.IO.Compression;
using System.Text;
using Factory.Domain.Profiles;

namespace Factory.Domain.Tests.Profiles;

/// <summary>Files the factory stores for a project (T-036): import, normalization, skill checks, diff, zip.</summary>
public sealed class ProjectFilesTests
{
    private const string Skill = "---\nname: review\ndescription: How we review.\n---\nRun `bash ${CLAUDE_SKILL_DIR}/scripts/check.sh`, see [rules](references/rules.md).\n";

    private static ImportEntry Text(string path, string text, bool executable = false) => new(path, Encoding.UTF8.GetBytes(text), executable);

    private static ProjectFileTree Tree(params (string Path, string Text)[] files) =>
        new(files.Select(f => ProjectFile.FromText(f.Path, f.Text)));

    [Fact]
    public void Import_keeps_factory_files_claude_skills_and_rules_and_leaves_the_rest_out()
    {
        var (tree, issues) = ProjectFilesImport.Select(
        [
            Text(".factory/factory.yaml", "version: 2\n"),
            Text(".factory/prompts/implement.md", "Be careful."),
            Text(".claude/skills/review/SKILL.md", Skill),
            Text(".claude/settings.json", "{}"),
            Text(".claude/CLAUDE.md", "Claude rules"),
            Text("AGENTS.md", "Agent rules"),
            Text("src/Program.cs", "class P {}"),
        ]);

        Assert.Equal(
            [".factory/prompts/implement.md", ".factory/skills/review/SKILL.md", "AGENTS.md", "CLAUDE.md"],
            tree.Files.Select(f => f.Path));
        var skipped = Assert.Single(issues);
        Assert.Equal(ProjectFiles.ProfileSkipped, skipped.Code);
        Assert.False(skipped.Blocking);
    }

    [Fact]
    public void Archive_of_a_repository_folder_is_read_from_inside_that_folder()
    {
        var (tree, _) = ProjectFilesImport.Select([Text("orders-api/.factory/prompts/a.md", "x"), Text("orders-api/AGENTS.md", "y")]);

        Assert.Equal([".factory/prompts/a.md", "AGENTS.md"], tree.Files.Select(f => f.Path));
    }

    [Fact]
    public void Skill_in_factory_folder_wins_over_a_claude_skill_of_the_same_name()
    {
        var (tree, issues) = ProjectFilesImport.Select(
        [
            Text(".factory/skills/review/SKILL.md", Skill),
            Text(".claude/skills/review/SKILL.md", "other"),
            Text(".claude/skills/review/extra.md", "other"),
        ]);

        Assert.Equal([".factory/skills/review/SKILL.md"], tree.Files.Select(f => f.Path));
        Assert.Equal(ProjectFiles.SkillConflict, Assert.Single(issues).Code);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/x.md")]
    [InlineData(".factory/a/../../b.md")]
    public void Paths_outside_the_root_are_refused(string path)
    {
        var (tree, issues) = ProjectFilesImport.Select([Text(path, "x")]);

        Assert.Equal(0, tree.Count);
        Assert.Equal(ProjectFiles.PathInvalid, Assert.Single(issues).Code);
        Assert.True(issues[0].Blocking);
    }

    [Fact]
    public void Scripts_from_windows_get_the_executable_flag_and_lf_line_ends()
    {
        var (tree, _) = ProjectFilesImport.Select(
        [
            Text(".factory/skills/review/scripts/check.sh", "echo ok\r\nexit 0\r\n"),
            Text(".factory/hooks/lint", "#!/usr/bin/env python3\r\nprint(1)\r\n"),
            Text(".factory/prompts/a.md", "line\r\n"),
        ]);

        var script = tree.Get(".factory/skills/review/scripts/check.sh")!;
        Assert.True(script.Executable);
        Assert.Equal("echo ok\nexit 0\n", script.Text());
        Assert.True(tree.Get(".factory/hooks/lint")!.Executable);
        Assert.Equal("#!/usr/bin/env python3\nprint(1)\n", tree.Get(".factory/hooks/lint")!.Text());

        // Prose keeps its line ends and is not a program.
        Assert.False(tree.Get(".factory/prompts/a.md")!.Executable);
        Assert.Equal("line\r\n", tree.Get(".factory/prompts/a.md")!.Text());
    }

    [Fact]
    public void Well_formed_skill_with_references_and_scripts_has_no_issues()
    {
        var tree = Tree(
            (".factory/skills/review/SKILL.md", Skill),
            (".factory/skills/review/references/rules.md", "See [the skill](../SKILL.md)."),
            (".factory/skills/review/scripts/check.sh", "echo ok\n"));

        Assert.Empty(ProjectFiles.Check(tree));
        Assert.Equal([".factory/skills/review"], tree.SkillFolders);
    }

    [Fact]
    public void Skill_checks_report_front_matter_links_hard_paths_and_arguments()
    {
        var tree = Tree(
            (".factory/skills/a/SKILL.md", "---\ndescription: A.\nallowed-tools: Bash\n---\nUse $ARGUMENTS and [x](../../prompts/a.md) and [y](missing.md).\nRun .claude/skills/a/run.sh\n"),
            (".factory/skills/b/SKILL.md", "---\nname: b\n---\nNo description.\n"),
            (".factory/skills/c/SKILL.md", "No front matter at all.\n"));

        var issues = ProjectFiles.Check(tree);

        Assert.Contains(issues, i => i is { Code: ProjectFiles.NameMissing, Blocking: false, Path: ".factory/skills/a/SKILL.md" });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.AllowedTools, Blocking: false });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.Arguments, Blocking: false, Line: 5 });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.LinkOutside, Blocking: true });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.LinkMissing, Blocking: false });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.HardPath, Blocking: false, Line: 6 });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.DescriptionMissing, Blocking: true, Path: ".factory/skills/b/SKILL.md" });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.FrontMatterMissing, Blocking: true, Path: ".factory/skills/c/SKILL.md" });
    }

    [Fact]
    public void Secrets_and_oversized_skills_block_a_version()
    {
        var big = new string('x', (int)ProjectFiles.MaxSkillBytes + 1);
        var tree = Tree(
            (".factory/skills/a/SKILL.md", Skill),
            (".factory/skills/a/data.txt", big),
            (".factory/hooks/deploy.sh", "TOKEN=ghp_0123456789abcdefghijklmnopqrstuvwxyzAB\n"));

        var issues = ProjectFiles.Check(tree);

        Assert.Contains(issues, i => i is { Code: ProjectFiles.SkillTooLarge, Blocking: true, Path: ".factory/skills/a" });
        Assert.Contains(issues, i => i is { Code: ProjectFiles.SecretFound, Blocking: true, Path: ".factory/hooks/deploy.sh", Line: 1 });
    }

    [Fact]
    public void Diff_lists_added_removed_and_changed_files_with_text_diffs()
    {
        var before = Tree(("AGENTS.md", "one\ntwo\n"), (".factory/prompts/a.md", "a"));
        var after = Tree(("AGENTS.md", "one\nthree\n"), (".factory/prompts/b.md", "b"))
            .With(new ProjectFile(".factory/img.png", [0x89, 0x50, 0x00, 0x01], false));

        var changes = ProjectFiles.Diff(before, after);

        Assert.Equal(
            [(".factory/img.png", FileChangeKind.Added), (".factory/prompts/a.md", FileChangeKind.Removed), (".factory/prompts/b.md", FileChangeKind.Added), ("AGENTS.md", FileChangeKind.Modified)],
            changes.Select(c => (c.Path, c.Change)));
        Assert.Null(changes[0].Diff);
        Assert.Contains("-two\n+three\n", changes[3].Diff, StringComparison.Ordinal);
    }

    [Fact]
    public void Zip_round_trip_keeps_bytes_and_the_executable_flag()
    {
        var tree = new ProjectFileTree(
        [
            ProjectFile.FromText(".factory/skills/a/SKILL.md", Skill),
            ProjectFile.FromText(".factory/skills/a/scripts/run.sh", "echo ok\n", executable: true),
            new ProjectFile(".factory/skills/a/logo.png", [0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF], false),
        ]);

        using var zip = new MemoryStream(ProjectFilesImport.ToZip(tree));
        var (read, issues) = ProjectFilesImport.Select(ProjectFilesImport.FromZip(zip));

        Assert.Empty(issues);
        Assert.Empty(ProjectFiles.Diff(tree, read));
        Assert.True(read.Get(".factory/skills/a/logo.png")!.IsBinary);
    }

    [Fact]
    public void Zip_made_on_windows_without_modes_still_marks_scripts_executable()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = archive.CreateEntry(@".factory\skills\a\scripts\run.sh").Open();
            stream.Write(Encoding.UTF8.GetBytes("echo ok\r\n"));
        }

        buffer.Position = 0;
        var (tree, _) = ProjectFilesImport.Select(ProjectFilesImport.FromZip(buffer));

        var script = tree.Get(".factory/skills/a/scripts/run.sh")!;
        Assert.True(script.Executable);
        Assert.Equal("echo ok\n", script.Text());
    }

    [Fact]
    public void Tree_edits_replace_a_file_and_remove_a_whole_folder()
    {
        var tree = Tree((".factory/skills/a/SKILL.md", Skill), (".factory/skills/a/refs/x.md", "x"), ("AGENTS.md", "rules"));

        var edited = tree.With(ProjectFile.FromText("AGENTS.md", "new rules")).Without(".factory/skills/a");

        Assert.Equal(["AGENTS.md"], edited.Files.Select(f => f.Path));
        Assert.Equal("new rules", edited.Text("AGENTS.md"));
        Assert.Equal(["SKILL.md", "refs/x.md"], tree.Folder(".factory/skills/a").Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(".factory/skills/a/SKILL.md", true)]
    [InlineData("AGENTS.md", true)]
    [InlineData("CLAUDE.md", true)]
    [InlineData(".factory/factory.yaml", false)]
    [InlineData("src/Program.cs", false)]
    [InlineData(".claude/settings.json", false)]
    public void Only_profile_files_and_agent_rules_are_stored(string path, bool stored) =>
        Assert.Equal(stored, ProjectFiles.IsStoredPath(path));

    [Fact]
    public void A_file_where_a_folder_is_needed_and_paths_differing_in_case_block_a_version()
    {
        var tree = Tree(
            (".factory/skills/x", "a file"),
            (".factory/skills/x/SKILL.md", "a skill"),
            (".factory/prompts/A.md", "one"),
            (".factory/prompts/a.md", "two"),
            (".factory/Notes/one.md", "one"),
            (".factory/notes/two.md", "two"));

        var found = ProjectFiles.Collisions(tree).ToList();

        Assert.Equal([".factory/notes/two.md", ".factory/prompts/a.md", ".factory/skills/x"], found.Select(i => i.Path).Order(StringComparer.Ordinal));
        Assert.All(found, i => Assert.True(i is { Code: ProjectFiles.PathCollision, Blocking: true }));
        Assert.Contains(ProjectFiles.Check(tree), i => i.Code == ProjectFiles.PathCollision);
    }

    [Fact]
    public void Import_preview_shows_no_diff_of_a_file_with_a_secret()
    {
        var result = ProjectFilesImport.Import(
            [Text(".factory/hooks/deploy.sh", "TOKEN=ghp_0123456789abcdefghijklmnopqrstuvwxyzAB\n"), Text("AGENTS.md", "Rules.\n")], ProjectFileTree.Empty);

        Assert.Null(result.Changes.Single(c => c.Path == ".factory/hooks/deploy.sh").Diff);
        Assert.NotNull(result.Changes.Single(c => c.Path == "AGENTS.md").Diff);
    }

    [Fact]
    public void Digest_names_the_files_an_import_would_store()
    {
        var one = ProjectFilesImport.Import([Text("AGENTS.md", "Rules.\n")], ProjectFileTree.Empty);
        var same = ProjectFilesImport.Import([Text("AGENTS.md", "Rules.\n")], ProjectFileTree.Empty);
        var other = ProjectFilesImport.Import([Text("AGENTS.md", "Other rules.\n")], ProjectFileTree.Empty);

        Assert.Matches("^[0-9a-f]{64}$", one.Digest);
        Assert.Equal(one.Digest, same.Digest);
        Assert.NotEqual(one.Digest, other.Digest);
    }

    [Fact]
    public void Archive_with_more_entries_than_the_factory_reads_is_refused()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i <= ProjectFilesImport.MaxEntries; i++)
            {
                archive.CreateEntry($".factory/f{i}.md");
            }
        }

        buffer.Position = 0;
        Assert.Throws<InvalidDataException>(() => ProjectFilesImport.FromZip(buffer));
    }

    [Fact]
    public void Folder_import_reads_the_taken_folders_and_refuses_a_link_inside_them()
    {
        var root = Directory.CreateTempSubdirectory("factory-files-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".factory", "skills", "a"));
            File.WriteAllText(Path.Combine(root, ".factory", "skills", "a", "SKILL.md"), Skill);
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), "Rules.");
            Assert.Equal([".factory/skills/a/SKILL.md", "AGENTS.md"], ProjectFilesImport.FromDirectory(root).Select(e => e.Path).Order(StringComparer.Ordinal));

            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, ".factory", "outside"), Path.GetTempPath());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return; // creating links needs a privilege Windows does not always give
            }

            var refused = Assert.Throws<ImportLinkException>(() => ProjectFilesImport.FromDirectory(root));
            Assert.Equal(".factory/outside", refused.Path);
        }
        finally
        {
            var link = Path.Combine(root, ".factory", "outside");
            if (new DirectoryInfo(link).LinkTarget is not null)
            {
                Directory.Delete(link); // the link only, never what it points to
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Folder_import_of_a_claude_skills_claude_or_factory_folder_reads_it_at_its_place_in_a_checkout()
    {
        var root = Directory.CreateTempSubdirectory("factory-files-").FullName;
        try
        {
            var claude = Path.Combine(root, ".claude");
            Directory.CreateDirectory(Path.Combine(claude, "skills", "review"));
            File.WriteAllText(Path.Combine(claude, "skills", "review", "SKILL.md"), Skill);
            File.WriteAllText(Path.Combine(claude, "CLAUDE.md"), "Rules.");
            Directory.CreateDirectory(Path.Combine(root, ".factory", "prompts"));
            File.WriteAllText(Path.Combine(root, ".factory", "prompts", "plan.md"), "Plan.");

            string[] Paths(string folder) => [.. ProjectFilesImport.FromDirectory(folder).Select(e => e.Path).Order(StringComparer.Ordinal)];

            Assert.Equal([".claude/skills/review/SKILL.md"], Paths(Path.Combine(claude, "skills")));
            Assert.Equal([".claude/CLAUDE.md", ".claude/skills/review/SKILL.md"], Paths(claude));
            Assert.Equal([".factory/prompts/plan.md"], Paths(Path.Combine(root, ".factory")));
            // A checkout's root is read as one, whatever it is called.
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Assert.Equal([".claude/CLAUDE.md", ".claude/skills/review/SKILL.md", ".factory/prompts/plan.md"], Paths(root));
            Assert.Equal([".factory/skills/review/SKILL.md"], ProjectFilesImport.Select(ProjectFilesImport.FromDirectory(Path.Combine(claude, "skills"))).Tree.Files.Select(f => f.Path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
