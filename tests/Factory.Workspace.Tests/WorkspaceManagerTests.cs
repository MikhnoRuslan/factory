using Factory.Domain.Risk;

namespace Factory.Workspace.Tests;

/// <summary>Worktree per task: fresh base, a commit per round, reset before a retry, cleanup, parallel tasks.</summary>
public sealed class WorkspaceManagerTests : IAsyncLifetime
{
    private GitFixture _git = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkspaceManager Manager => _git.Manager;

    public async ValueTask InitializeAsync() => _git = await GitFixture.CreateAsync();

    public async ValueTask DisposeAsync() => await _git.DisposeAsync();

    [Fact]
    public async Task Task_gets_a_worktree_on_its_own_branch_from_the_default_branch()
    {
        var head = await _git.RunAsync(_git.Origin, "rev-parse", "main");

        var workspace = await Manager.EnsureAsync(_git.Request(7), Ct);

        Assert.Equal((Manager.WorktreePath(1, 7), "factory/7", head), (workspace.Path, workspace.Branch, workspace.BaseCommit));
        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
        Assert.Equal("factory/7", await _git.RunAsync(workspace.Path, "rev-parse", "--abbrev-ref", "HEAD"));
    }

    [Fact]
    public async Task Push_puts_the_task_branch_on_the_remote_and_overwrites_it_after_a_reset()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(5), Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "round1.cs"), "class Round1 {}", Ct);
        var round1 = await Manager.CommitAsync(workspace, "factory: round 1", Ct);

        Assert.Equal(round1, await Manager.PushAsync(workspace, Ct));
        Assert.Equal(round1, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/factory/5"));

        // A retry rewrites the task branch; the next push replaces the remote one.
        await Manager.ResetAsync(workspace, workspace.BaseCommit, Ct);
        var retried = await Manager.CommitAsync(workspace, "factory: round 1, retried", Ct);

        // The push expects the remote to still have what the factory pushed before (T-047).
        Assert.Equal(retried, await Manager.PushAsync(workspace with { PushedCommit = round1 }, Ct));
        Assert.Equal(retried, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/factory/5"));
    }

    [Fact]
    public async Task Fetch_and_push_get_the_credentials_for_the_remote_url()
    {
        // The project URL does not exist; only the environment from the credentials redirects git to the real remote,
        // so the clone, the fetch and the push succeed only if every one of them gets it.
        const string url = "https://example.invalid/acme/orders-api.git";
        var credentials = new RedirectingCredentials(url, _git.Origin.Replace('\\', '/'));
        var manager = new WorkspaceManager(new WorkspaceOptions { Root = _git.WorkspaceRoot }, credentials);

        var workspace = await manager.EnsureAsync(new WorkspaceRequest(2, 9, url, "main"), Ct);
        var commit = await manager.CommitAsync(workspace, "factory: round 1", Ct);
        await manager.PushAsync(workspace, Ct);

        Assert.Equal(commit, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/factory/9"));
        Assert.All(credentials.Asked, asked => Assert.Equal(url, asked));
        Assert.True(credentials.Asked.Count >= 2);
    }

    [Fact]
    public async Task Credentials_config_is_added_to_the_runtime_config_the_factory_already_has()
    {
        // A harmless key: other tests running at the same time see it too.
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "factory-test.inherited");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "yes");
        try
        {
            var config = new Dictionary<string, string> { ["factory-test.added"] = "also" };

            var inherited = await _git.Git.RunAsync(_git.Root, ["config", "--get", "factory-test.inherited"], config, Ct);
            var added = await _git.Git.RunAsync(_git.Root, ["config", "--get", "factory-test.added"], config, Ct);

            Assert.Equal(("yes", "also"), (inherited, added));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", null);
        }
    }

    [Fact]
    public async Task Changed_project_url_is_used_for_the_next_fetch()
    {
        await Manager.EnsureAsync(_git.Request(1), Ct);
        var moved = Path.Combine(_git.Root, "moved.git");
        Directory.Move(_git.Origin, moved);

        var workspace = await Manager.EnsureAsync(new WorkspaceRequest(1, 2, moved, "main"), Ct);

        Assert.Equal(moved, await _git.RunAsync(_git.Root, "--git-dir", Manager.RepositoryPath(1), "config", "--get", "remote.origin.url"));
        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
    }

    private sealed class RedirectingCredentials(string url, string target) : IGitCredentials
    {
        public List<string> Asked { get; } = [];

        public IReadOnlyDictionary<string, string> ConfigFor(string remoteUrl)
        {
            lock (Asked)
            {
                Asked.Add(remoteUrl);
            }

            return new Dictionary<string, string> { [$"url.{target}.insteadOf"] = url };
        }
    }

    [Fact]
    public async Task New_task_starts_from_the_latest_default_branch()
    {
        await Manager.EnsureAsync(_git.Request(1), Ct);
        var newer = await _git.PushAsync(new Dictionary<string, string> { ["api.cs"] = "class Api {}" });

        var second = await Manager.EnsureAsync(_git.Request(2), Ct);

        Assert.Equal(newer, second.BaseCommit);
        Assert.True(File.Exists(Path.Combine(second.Path, "api.cs")));
    }

    [Fact]
    public async Task Existing_worktree_is_returned_as_is_with_its_base()
    {
        var first = await Manager.EnsureAsync(_git.Request(1), Ct);
        await _git.PushAsync(new Dictionary<string, string> { ["api.cs"] = "class Api {}" });

        var again = await Manager.EnsureAsync(_git.Request(1), Ct);

        Assert.Equal(first, again);
        Assert.False(File.Exists(Path.Combine(again.Path, "api.cs")));
    }

    [Fact]
    public async Task Stored_base_commit_wins_over_the_latest_one()
    {
        var old = await _git.RunAsync(_git.Origin, "rev-parse", "main");
        await _git.PushAsync(new Dictionary<string, string> { ["api.cs"] = "class Api {}" });

        var workspace = await Manager.EnsureAsync(_git.Request(3, baseCommit: old), Ct);

        Assert.Equal(old, await Manager.HeadAsync(workspace, Ct));
    }

    [Fact]
    public async Task Every_round_gets_a_commit_on_the_task_branch_even_without_changes()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(4), Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "retry.cs"), "class Retry {}", Ct);

        var round1 = await Manager.CommitAsync(workspace, "factory: round 1", Ct);
        var round2 = await Manager.CommitAsync(workspace, "factory: round 2", Ct);

        Assert.NotEqual(round1, round2);
        Assert.Equal(round2, await Manager.HeadAsync(workspace, Ct));
        Assert.Equal("factory: round 2\nfactory: round 1", await _git.RunAsync(workspace.Path, "log", "--format=%s", $"{workspace.BaseCommit}..HEAD"));
        Assert.Equal("Dark Factory <factory@localhost>", await _git.RunAsync(workspace.Path, "log", "-1", "--format=%an <%ae>"));
        Assert.Equal("", await _git.RunAsync(workspace.Path, "status", "--porcelain"));
    }

    [Fact]
    public async Task Run_folder_and_the_factorys_codex_skills_are_never_committed()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(30), Ct);
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".factory-run"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".factory-run", "task.json"), "{}", Ct);
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".agents", "skills", "factory-commit-and-pr"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".agents", "skills", "factory-commit-and-pr", "SKILL.md"), "x", Ct);
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".agents", "skills", "own"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".agents", "skills", "own", "SKILL.md"), "x", Ct);

        // The project's own skills stay visible to git; only the factory's are excluded.
        Assert.Equal("?? .agents/skills/own/SKILL.md", await _git.RunAsync(workspace.Path, "status", "--porcelain", "--untracked-files=all"));
    }

    [Fact]
    public async Task Reset_brings_a_retry_back_to_a_clean_start()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(5), Ct);
        var start = await Manager.HeadAsync(workspace, Ct);

        // What a dead agent may leave: a commit, edits, new files, build output, even another branch checked out.
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "half.cs"), "class Half", Ct);
        await Manager.CommitAsync(workspace, "half-done", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "broken", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "notes.txt"), "draft", Ct);
        Directory.CreateDirectory(Path.Combine(workspace.Path, "bin"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "bin", "app.dll"), "binary", Ct);
        await _git.RunAsync(workspace.Path, "checkout", "--quiet", "-b", "agent-experiment");

        await Manager.ResetAsync(workspace, start, Ct);

        Assert.Equal(start, await Manager.HeadAsync(workspace, Ct));
        Assert.Equal("factory/5", await _git.RunAsync(workspace.Path, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("", await _git.RunAsync(workspace.Path, "status", "--porcelain", "--ignored"));
        Assert.Equal("# orders-api\n", (await File.ReadAllTextAsync(Path.Combine(workspace.Path, "README.md"), Ct)).ReplaceLineEndings("\n"));
        Assert.False(File.Exists(Path.Combine(workspace.Path, "half.cs")));
        Assert.False(Directory.Exists(Path.Combine(workspace.Path, "bin")));
    }

    [Fact]
    public async Task Removing_a_worktree_keeps_its_branch_and_the_task_can_continue_on_it()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(6), Ct);
        var round = await Manager.CommitAsync(workspace, "factory: round 1", Ct);

        Assert.True(await Manager.TryRemoveAsync(1, 6, Ct));

        Assert.False(Directory.Exists(workspace.Path));
        Assert.Equal(round, await _git.RunAsync(Manager.RepositoryPath(1), "rev-parse", "factory/6"));
        Assert.Empty(Manager.ListWorktrees());

        var again = await Manager.EnsureAsync(_git.Request(6, baseCommit: workspace.BaseCommit), Ct);
        Assert.Equal((round, workspace.BaseCommit), (await Manager.HeadAsync(again, Ct), again.BaseCommit));
    }

    [Fact]
    public async Task Worktree_folder_deleted_by_hand_is_recreated()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(8), Ct);
        Directory.Delete(workspace.Path, recursive: true);

        var again = await Manager.EnsureAsync(_git.Request(8, baseCommit: workspace.BaseCommit), Ct);

        Assert.True(File.Exists(Path.Combine(again.Path, "README.md")));
    }

    [Fact]
    public async Task Two_tasks_in_one_repository_do_not_see_each_others_work()
    {
        var a = await Manager.EnsureAsync(_git.Request(10), Ct);
        var b = await Manager.EnsureAsync(_git.Request(11), Ct);

        await Task.WhenAll(CommitManyAsync(a, "a"), CommitManyAsync(b, "b"));

        Assert.Equal("20", await _git.RunAsync(a.Path, "rev-list", "--count", $"{a.BaseCommit}..HEAD"));
        Assert.Equal("20", await _git.RunAsync(b.Path, "rev-list", "--count", $"{b.BaseCommit}..HEAD"));
        Assert.True(File.Exists(Path.Combine(a.Path, "a-19.txt")));
        Assert.False(File.Exists(Path.Combine(a.Path, "b-0.txt")));
        Assert.False(File.Exists(Path.Combine(b.Path, "a-0.txt")));
    }

    [Fact]
    public async Task Tasks_created_at_once_share_one_clone()
    {
        var workspaces = await Task.WhenAll(Enumerable.Range(20, 6).Select(id => Manager.EnsureAsync(_git.Request(id), Ct)));

        Assert.Equal(6, workspaces.Select(w => w.Path).Distinct().Count());
        Assert.Single(Directory.GetDirectories(Path.Combine(_git.WorkspaceRoot, "repos")));
        Assert.Equal(6, Manager.ListWorktrees().Count);
    }

    [Fact]
    public async Task Branch_on_the_remote_named_like_a_task_branch_is_not_the_task_branch()
    {
        await _git.RunAsync(_git.Origin, "branch", "factory/12", "main");
        await _git.PushAsync(new Dictionary<string, string> { ["api.cs"] = "class Api {}" });
        var head = await _git.RunAsync(_git.Origin, "rev-parse", "main");

        var workspace = await Manager.EnsureAsync(_git.Request(12), Ct);

        Assert.Equal(head, await Manager.HeadAsync(workspace, Ct));
    }

    [Fact]
    public async Task Broken_repository_folder_is_recreated()
    {
        Directory.CreateDirectory(Manager.RepositoryPath(1));

        var workspace = await Manager.EnsureAsync(_git.Request(13), Ct);

        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
    }

    [Fact]
    public async Task Stored_base_missing_from_an_old_cache_is_fetched()
    {
        await Manager.EnsureAsync(_git.Request(14), Ct);
        var newer = await _git.PushAsync(new Dictionary<string, string> { ["api.cs"] = "class Api {}" });

        var workspace = await Manager.EnsureAsync(_git.Request(15, baseCommit: newer), Ct);

        Assert.Equal(newer, await Manager.HeadAsync(workspace, Ct));
    }

    [Theory]
    [InlineData("-main")]
    [InlineData("main~1")]
    [InlineData("--upload-pack=evil")]
    public async Task Branch_names_that_are_options_or_expressions_are_refused(string branch)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Manager.EnsureAsync(_git.Request(16, branch: branch), Ct));
    }

    [Fact]
    public async Task Base_commit_must_be_a_commit_id()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Manager.EnsureAsync(_git.Request(17, baseCommit: "HEAD~1"), Ct));
    }

    [Fact]
    public async Task Worktree_is_not_removed_while_its_task_lock_is_held()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(18), Ct);
        await using (await Manager.LockTaskAsync(1, 18, Ct))
        {
            Assert.False(await Manager.TryRemoveAsync(1, 18, Ct));
        }

        Assert.True(Directory.Exists(workspace.Path) && await Manager.TryRemoveAsync(1, 18, Ct));
    }

    [Fact]
    public async Task Relative_root_is_resolved_once()
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(_git.Root, "relative"));
        var manager = new WorkspaceManager(new WorkspaceOptions { Root = relative });

        var workspace = await manager.EnsureAsync(_git.Request(19), Ct);

        Assert.True(Path.IsPathRooted(workspace.Path) && File.Exists(Path.Combine(workspace.Path, "README.md")));
    }

    [Fact]
    public async Task Unknown_default_branch_is_a_git_error()
    {
        var error = await Assert.ThrowsAsync<GitException>(() => Manager.EnsureAsync(_git.Request(9, branch: "develop"), Ct));

        Assert.Contains("develop", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_files_come_with_their_lines_kind_and_generated_mark_and_a_diff_can_leave_some_out()
    {
        var workspace = await Manager.EnsureAsync(_git.Request(21), Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "README.md"), "# orders-api\n\nExports.\n", Ct);
        Directory.CreateDirectory(Path.Combine(workspace.Path, "src"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "src", "Client.cs"), "// <auto-generated />\nclass Client {}\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "yarn.lock"), "a\nb\nc\n", Ct);
        var first = await Manager.CommitAsync(workspace, "factory: round 1", Ct);

        var files = (await Manager.ChangedFileStatsAsync(workspace, workspace.BaseCommit, cancellationToken: Ct)).ToDictionary(f => f.Path);

        Assert.Equal(new ChangedFile("README.md", DiffChangeKind.Modified, 2, 0), files["README.md"]);
        Assert.Equal(new ChangedFile("src/Client.cs", DiffChangeKind.Added, 2, 0, Generated: true), files["src/Client.cs"]);
        Assert.Equal(new ChangedFile("yarn.lock", DiffChangeKind.Added, 3, 0), files["yarn.lock"]);

        var diff = await Manager.DiffWithoutAsync(workspace, workspace.BaseCommit, null, ["yarn.lock", "src/Client.cs"], Ct);
        Assert.Contains("Exports.", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("yarn.lock", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("class Client", diff, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(workspace.Path, "docs"));
        File.Move(Path.Combine(workspace.Path, "README.md"), Path.Combine(workspace.Path, "docs", "README.md"));
        File.Delete(Path.Combine(workspace.Path, "yarn.lock"));
        await Manager.CommitAsync(workspace, "factory: round 2", Ct);

        var moved = await Manager.ChangedFileStatsAsync(workspace, first, cancellationToken: Ct);
        Assert.Contains(new ChangedFile("docs/README.md", DiffChangeKind.Renamed, 0, 0, OldPath: "README.md"), moved);
        Assert.Contains(new ChangedFile("yarn.lock", DiffChangeKind.Deleted, 0, 3), moved);

        // At a commit, the generated mark is read from that commit.
        var atFirst = await Manager.ChangedFileStatsAsync(workspace, workspace.BaseCommit, first, Ct);
        Assert.Contains(atFirst, f => f is { Path: "src/Client.cs", Generated: true });
    }

    private async Task CommitManyAsync(TaskWorkspace workspace, string prefix)
    {
        for (var i = 0; i < 20; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, $"{prefix}-{i}.txt"), $"{i}", Ct);
            await Manager.CommitAsync(workspace, $"{prefix} {i}", Ct);
        }
    }
}
