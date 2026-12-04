using Factory.AgentRunner;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.Workspace.Tests;

/// <summary>Worktrees around claimed steps: base stored once, start commit recorded, retries reset; cleanup of ended tasks.</summary>
public sealed class StepWorkspacesTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly Executor[] All = [Executor.Claude, Executor.Codex, Executor.Tool];

    private GitFixture _git = null!;
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private StepWorkspaces _steps = null!;
    private long _projectId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _git = await GitFixture.CreateAsync();
        _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var options = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(30) };
        var profiles = new ProfileCache();
        _broker = new StepBroker(_db, profiles, options);
        _engine = new TaskEngine(_db, profiles, options);
        _tasks = new TaskRepository(_db);
        var projects = new ProjectRepository(_db);
        _steps = new StepWorkspaces(_git.Manager, _broker, _tasks, projects, new ProfileRepository(_db));
        _projectId = (await projects.AddAsync(
            new NewProject("orders-api", "#5e6ad2", Scm.GitHub, _git.Origin, "main"),
            ProfileSource.Default,
            ProfileLoader.Defaults().Document!.ToJsonString(),
            cancellationToken: Ct)).Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _git.DisposeAsync();
    }

    [Fact]
    public async Task First_step_creates_the_worktree_and_stores_branch_and_base()
    {
        var id = await StartedTaskAsync();
        var claim = (await _broker.ClaimAsync("w1", All, Ct))!;

        await using var prepared = await _steps.PrepareAsync(claim, "w1", Ct);

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal(($"factory/{id}", await _git.RunAsync(_git.Origin, "rev-parse", "main")), (task.Branch, task.BaseCommit));
        Assert.Equal(task.BaseCommit, prepared!.Workspace.BaseCommit);
        Assert.Equal(task.BaseCommit, await StartCommitAsync(claim.StepRunId));
    }

    [Fact]
    public async Task Retry_after_a_crash_starts_from_the_first_attempts_start_commit()
    {
        await StartedTaskAsync();
        var first = (await _broker.ClaimAsync("w1", All, Ct))!;
        var firstPrepared = (await _steps.PrepareAsync(first, "w1", Ct))!;
        var workspace = firstPrepared.Workspace;
        var start = await _git.Manager.HeadAsync(workspace, Ct);

        // The first attempt commits and leaves junk, then its worker dies.
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "half.cs"), "class Half", Ct);
        await _git.Manager.CommitAsync(workspace, "half-done", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "junk.txt"), "junk", Ct);
        await firstPrepared.DisposeAsync();
        await ExpireLeaseAsync(first.StepRunId);

        var retry = (await _broker.ClaimAsync("w2", All, Ct))!;
        Assert.Equal((2, start), (retry.Attempt, retry.StartCommit));
        await using var prepared = (await _steps.PrepareAsync(retry, "w2", Ct))!;
        var again = prepared.Workspace;

        Assert.Equal(start, await _git.Manager.HeadAsync(again, Ct));
        Assert.Equal("", await _git.RunAsync(again.Path, "status", "--porcelain", "--ignored"));
        Assert.Equal(start, await StartCommitAsync(retry.StepRunId));
    }

    [Fact]
    public async Task Start_commit_is_recorded_once_per_step()
    {
        await StartedTaskAsync();
        var claim = (await _broker.ClaimAsync("w1", All, Ct))!;
        await using var prepared = (await _steps.PrepareAsync(claim, "w1", Ct))!;
        var workspace = prepared.Workspace;
        var start = await StartCommitAsync(claim.StepRunId);
        await _git.Manager.CommitAsync(workspace, "progress", Ct);

        Assert.True(await _broker.RecordStartCommitAsync(claim, "w1", await _git.Manager.HeadAsync(workspace, Ct), Ct));

        Assert.Equal(start, await StartCommitAsync(claim.StepRunId));
        Assert.False(await _broker.RecordStartCommitAsync(claim, "someone-else", "abc", Ct));
    }

    [Fact]
    public async Task Stale_worker_cannot_touch_the_worktree_of_the_next_attempt()
    {
        await StartedTaskAsync();
        var stale = (await _broker.ClaimAsync("w1", All, Ct))!;
        await (await _steps.PrepareAsync(stale, "w1", Ct))!.DisposeAsync();
        await ExpireLeaseAsync(stale.StepRunId);
        var current = (await _broker.ClaimAsync("w2", All, Ct))!;
        await using var working = (await _steps.PrepareAsync(current, "w2", Ct))!;
        await File.WriteAllTextAsync(Path.Combine(working.Workspace.Path, "progress.cs"), "class Progress", Ct);

        // The stale worker wakes up and tries to prepare again while the current attempt works: it waits for the task
        // lock, then sees it lost the step and leaves the worktree alone.
        var staleAgain = _steps.PrepareAsync(stale with { Attempt = 1 }, "w1", Ct);
        await Task.Delay(300, Ct);
        Assert.False(staleAgain.IsCompleted);
        await working.DisposeAsync();

        Assert.Null(await staleAgain);
        Assert.True(File.Exists(Path.Combine(working.Workspace.Path, "progress.cs")));
    }

    [Fact]
    public async Task Janitor_skips_a_worktree_someone_still_works_in()
    {
        var id = await StartedTaskAsync();
        var claim = (await _broker.ClaimAsync("w1", All, Ct))!;
        await using var working = (await _steps.PrepareAsync(claim, "w1", Ct))!;
        await using (var cancel = _db.CreateCommand($"UPDATE tasks SET status = 'cancelled', outcome = 'cancelled', finished_at = now() WHERE id = {id}"))
        {
            await cancel.ExecuteNonQueryAsync(Ct);
        }

        var janitor = new WorkspaceJanitor(_git.Manager, _tasks, NullLogger<WorkspaceJanitor>.Instance);

        Assert.Equal(0, await janitor.CleanAsync(Ct));
        Assert.True(Directory.Exists(working.Workspace.Path));
        await working.DisposeAsync();
        Assert.Equal(1, await janitor.CleanAsync(Ct));
    }

    [Fact]
    public async Task Deleted_project_keeps_a_worktree_in_use_until_the_janitor_finds_it_free()
    {
        var id = await StartedTaskAsync();
        var claim = (await _broker.ClaimAsync("w1", All, Ct))!;
        var working = (await _steps.PrepareAsync(claim, "w1", Ct))!;
        await using (var cancel = _db.CreateCommand($"UPDATE tasks SET status = 'cancelled', outcome = 'cancelled', finished_at = now() WHERE id = {id}"))
        {
            await cancel.ExecuteNonQueryAsync(Ct);
        }

        var projects = new ProjectRepository(_db);
        Assert.Equal(ProjectDeleteOutcome.Deleted, (await projects.DeleteAsync(_projectId, Ct)).Outcome);

        Assert.False(await _git.Manager.RemoveProjectAsync(_projectId, Ct));
        Assert.True(Directory.Exists(working.Workspace.Path));
        Assert.True(Directory.Exists(_git.Manager.RepositoryPath(_projectId)));
        Assert.Equal([_projectId], _git.Manager.ListProjectFolders());

        await working.DisposeAsync();
        var janitor = new WorkspaceJanitor(_git.Manager, _tasks, NullLogger<WorkspaceJanitor>.Instance, projects);
        await janitor.CleanAsync(Ct);

        Assert.False(Directory.Exists(working.Workspace.Path));
        Assert.False(Directory.Exists(_git.Manager.RepositoryPath(_projectId)));
        Assert.Empty(_git.Manager.ListProjectFolders());
    }

    [Fact]
    public async Task Base_commit_stays_the_first_one_stored()
    {
        var id = await StartedTaskAsync();

        var first = await _tasks.SetWorkspaceAsync(id, $"factory/{id}", "aaa", Ct);
        var second = await _tasks.SetWorkspaceAsync(id, "other", "bbb", Ct);

        Assert.Equal(($"factory/{id}", "aaa", $"factory/{id}", "aaa"), (first!.Value.Branch, first.Value.BaseCommit, second!.Value.Branch, second.Value.BaseCommit));
    }

    [Fact]
    public async Task Ticket_task_goes_on_the_template_branch_and_a_taken_name_gets_a_suffix()
    {
        // Someone started feature/ABC-7 on the remote before the factory took the ticket.
        await _git.RunAsync(_git.Origin, "branch", "feature/ABC-7", "main");
        var ticket = await StartedTaskAsync(TaskSource.Jira, "https://acme.atlassian.net/browse/ABC-7");
        var issue = await StartedTaskAsync(TaskSource.GitHub, "acme/orders-api#12");

        Assert.Equal("feature/ABC-7-2", (await _steps.EnsureAsync(ticket, Ct)).Branch);
        Assert.Equal("feature/12", (await _steps.EnsureAsync(issue, Ct)).Branch);
        Assert.Equal("feature/ABC-7-2", (await _tasks.GetAsync(ticket, Ct))!.Branch);
        Assert.Equal("feature/ABC-7", await _git.RunAsync(_git.Origin, "for-each-ref", "--format=%(refname:short)", "refs/heads/feature/ABC-7"));
    }

    [Fact]
    public async Task A_branch_the_name_would_be_under_sends_the_task_to_the_default_name()
    {
        // git cannot create feature/ABC-8 next to a branch named feature, whatever the suffix.
        await _git.RunAsync(_git.Origin, "branch", "feature", "main");
        var id = await StartedTaskAsync(TaskSource.Jira, "https://acme.atlassian.net/browse/ABC-8");

        Assert.Equal($"factory/{id}", (await _steps.EnsureAsync(id, Ct)).Branch);
    }

    [Fact]
    public async Task Manual_task_goes_on_the_branch_it_asked_for_or_the_next_free_one()
    {
        var first = await StartedTaskAsync(branch: "fix/login");
        var second = await StartedTaskAsync(branch: "fix/login");
        var plain = await StartedTaskAsync();

        Assert.Equal("fix/login", (await _steps.EnsureAsync(first, Ct)).Branch);
        Assert.Equal("fix/login-2", (await _steps.EnsureAsync(second, Ct)).Branch);
        Assert.Equal($"factory/{plain}", (await _steps.EnsureAsync(plain, Ct)).Branch);
    }

    [Fact]
    public async Task Push_rewrites_the_factorys_own_branch_but_never_one_someone_else_moved()
    {
        var id = await StartedTaskAsync(branch: "feature/export");
        var workspace = await _steps.EnsureAsync(id, Ct);
        await _git.Manager.CommitAsync(workspace, "round 1", Ct);
        var pushed = await _steps.PushAsync(workspace, Ct);
        Assert.Equal(pushed, (await _tasks.GetAsync(id, Ct))!.PushedCommit);

        // A taken round rewrites the branch: the remote still has what the factory pushed, so the push goes through.
        workspace = await _steps.EnsureAsync(id, Ct);
        await _git.Manager.ResetAsync(workspace, workspace.BaseCommit, Ct);
        await _git.Manager.CommitAsync(workspace, "round 2", Ct);
        var rewritten = await _steps.PushAsync(workspace, Ct);
        Assert.Equal(rewritten, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/feature/export"));

        // Someone moves the branch: the next push refuses to overwrite it.
        await _git.RunAsync(_git.Origin, "update-ref", "refs/heads/feature/export", workspace.BaseCommit);
        workspace = await _steps.EnsureAsync(id, Ct);
        await _git.Manager.CommitAsync(workspace, "fix", Ct);
        var conflict = await Assert.ThrowsAsync<BranchConflictException>(() => _steps.PushAsync(workspace, Ct));
        Assert.Equal("feature/export", conflict.Branch);
        Assert.Equal(workspace.BaseCommit, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/feature/export"));
    }

    [Fact]
    public async Task A_deleted_task_branch_is_pushed_again()
    {
        // The SCM deleted the branch after its PR was merged; a retried publish recreates it instead of stopping.
        var id = await StartedTaskAsync(branch: "feature/merged");
        var workspace = await _steps.EnsureAsync(id, Ct);
        await _git.Manager.CommitAsync(workspace, "work", Ct);
        var pushed = await _steps.PushAsync(workspace, Ct);
        await _git.RunAsync(_git.Origin, "branch", "-D", "feature/merged");

        Assert.Equal(pushed, await _steps.PushAsync(await _steps.EnsureAsync(id, Ct), Ct));
        Assert.Equal(pushed, await _git.RunAsync(_git.Origin, "rev-parse", "refs/heads/feature/merged"));
    }

    [Fact]
    public async Task First_push_refuses_a_branch_created_after_the_name_was_chosen_and_accepts_its_own_unrecorded_push()
    {
        var id = await StartedTaskAsync(branch: "feature/race");
        var workspace = await _steps.EnsureAsync(id, Ct);
        await _git.Manager.CommitAsync(workspace, "work", Ct);
        await _git.RunAsync(_git.Origin, "branch", "feature/race", "main");

        await Assert.ThrowsAsync<BranchConflictException>(() => _steps.PushAsync(workspace, Ct));

        // A push that went through before a crash kept it from being recorded is not a conflict on the retry.
        var other = await StartedTaskAsync(branch: "feature/crash");
        var crashed = await _steps.EnsureAsync(other, Ct);
        await _git.Manager.CommitAsync(crashed, "work", Ct);
        var commit = await _git.Manager.PushAsync(crashed, Ct);
        Assert.Equal(commit, await _steps.PushAsync(await _steps.EnsureAsync(other, Ct), Ct));
    }

    [Fact]
    public async Task Janitor_removes_worktrees_of_ended_and_unknown_tasks_only()
    {
        var running = await StartedTaskAsync();
        var done = await StartedTaskAsync();
        await _steps.EnsureAsync(running, Ct);
        await _steps.EnsureAsync(done, Ct);
        await _git.Manager.EnsureAsync(_git.Request(999_999, _projectId), Ct);
        await using (var finish = _db.CreateCommand($"UPDATE tasks SET status = 'cancelled', outcome = 'cancelled', finished_at = now() WHERE id = {done}"))
        {
            await finish.ExecuteNonQueryAsync(Ct);
        }

        var janitor = new WorkspaceJanitor(_git.Manager, _tasks, NullLogger<WorkspaceJanitor>.Instance);
        var removed = await janitor.CleanAsync(Ct);

        Assert.Equal(2, removed);
        Assert.Equal([(_projectId, running)], _git.Manager.ListWorktrees());
        Assert.NotEmpty(await _git.RunAsync(_git.Manager.RepositoryPath(_projectId), "rev-parse", $"factory/{done}"));
    }

    private async Task<long> StartedTaskAsync(TaskSource source = TaskSource.Manual, string? reference = null, string? branch = null)
    {
        var (task, _) = await _tasks.AddAsync(new NewTask(_projectId, source, reference, "task", "d", Branch: branch), Ct);
        await _engine.AdmitAllAsync(Ct);
        return task.Id;
    }

    private async Task<string?> StartCommitAsync(long stepRunId)
    {
        await using var command = _db.CreateCommand($"SELECT start_commit FROM step_runs WHERE id = {stepRunId}");
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    private async Task ExpireLeaseAsync(long stepRunId)
    {
        await using var command = _db.CreateCommand($"UPDATE step_runs SET lease_until = now() - interval '1 second' WHERE id = {stepRunId}");
        await command.ExecuteNonQueryAsync(Ct);
    }
}
