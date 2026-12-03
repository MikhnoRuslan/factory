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
        _steps = new StepWorkspaces(_git.Manager, _broker, _tasks, projects);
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
        var second = await _tasks.SetWorkspaceAsync(id, $"factory/{id}", "bbb", Ct);

        Assert.Equal(("aaa", "aaa"), (first.BaseCommit, second.BaseCommit));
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

    private async Task<long> StartedTaskAsync()
    {
        var (task, _) = await _tasks.AddAsync(new NewTask(_projectId, TaskSource.Jira, $"REF-{Guid.NewGuid():N}", "task", "d"), Ct);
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
