using Factory.Domain;
using Factory.Testing;
using Npgsql;

namespace Factory.Data.Tests;

public sealed class ProjectRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    [Fact]
    public async Task Added_project_reads_back_with_its_first_profile()
    {
        var projects = new ProjectRepository(DataSource);

        var project = await projects.AddAsync(TestData.Project("orders-api"), ProfileSource.Repo, """{"steps":[]}""", "abc123", Ct);

        Assert.Equal(project, await projects.GetAsync(project.Id, Ct));
        Assert.Equal(Scm.GitHub, project.Scm);
        var profile = await new ProfileRepository(DataSource).GetCurrentAsync(project.Id, Ct);
        Assert.NotNull(profile);
        Assert.Equal((1, ProfileSource.Repo, "abc123"), (profile.Version, profile.Source, profile.RepoCommit));
        Assert.Equal("""{"steps": []}""", profile.ProfileJson);
    }

    [Fact]
    public async Task Lists_projects_by_name()
    {
        var projects = new ProjectRepository(DataSource);
        await projects.AddAsync(TestData.Project("payments"), ProfileSource.Default, "{}", cancellationToken: Ct);
        await projects.AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct);

        var names = (await projects.ListAsync(Ct)).Select(p => p.Name);

        Assert.Equal(["orders-api", "payments"], names);
    }

    [Fact]
    public async Task Rejects_a_second_project_with_the_same_name_and_keeps_no_profile()
    {
        var projects = new ProjectRepository(DataSource);
        await projects.AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct);

        var duplicate = TestData.Project("orders-api") with { RepoUrl = "https://github.com/acme/other" };
        var error = await Assert.ThrowsAsync<PostgresException>(
            () => projects.AddAsync(duplicate, ProfileSource.Default, "{}", cancellationToken: Ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        await using var count = DataSource.CreateCommand("SELECT count(*) FROM project_profiles");
        Assert.Equal(1L, await count.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_profile_saves_get_consecutive_versions()
    {
        var project = await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct);
        var profiles = new ProfileRepository(DataSource);

        var saved = await Task.WhenAll(Enumerable.Range(0, 10).Select(
            i => profiles.AddVersionAsync(project.Id, ProfileSource.Ui, $$"""{"n":{{i}}}""", cancellationToken: Ct)));

        Assert.Equal(Enumerable.Range(2, 10), saved.Select(p => p.Version).Order());
        Assert.Equal(11, (await profiles.GetCurrentAsync(project.Id, Ct))!.Version);
        Assert.Equal(ProfileSource.Default, (await profiles.GetVersionAsync(project.Id, 1, Ct))!.Source);
    }

    [Fact]
    public async Task Profile_for_a_missing_project_is_rejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ProfileRepository(DataSource).AddVersionAsync(404, ProfileSource.Ui, "{}", cancellationToken: Ct));
    }
}

public sealed class TaskRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private long _projectId;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _projectId = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
    }

    [Fact]
    public async Task Manual_task_is_queued_with_a_created_event_by_a_human()
    {
        var tasks = new TaskRepository(DataSource);

        var (task, created) = await tasks.AddAsync(new NewTask(_projectId, TaskSource.Manual, null, "Add export", "CSV export of orders"), Ct);

        Assert.True(created);
        Assert.Equal(task, await tasks.GetAsync(task.Id, Ct));
        Assert.Equal((FactoryTaskStatus.Queued, 0, 0, null), (task.Status, task.CriticRound, task.FixCount, task.WaitingKind));
        var createdEvent = Assert.Single(await tasks.ListEventsAsync(task.Id, Ct));
        Assert.Equal(("created", EventActor.Human), (createdEvent.Kind, createdEvent.Actor));
    }

    [Fact]
    public async Task Repeated_tracker_task_returns_the_existing_one()
    {
        var tasks = new TaskRepository(DataSource);
        var issue = new NewTask(_projectId, TaskSource.GitHub, "acme/orders-api#42", "Fix rounding", "Totals are off by a cent");

        var (first, _) = await tasks.AddAsync(issue, Ct);
        var (second, created) = await tasks.AddAsync(issue with { Title = "Edited title" }, Ct);

        Assert.False(created);
        Assert.Equal(first, second);
        Assert.Single(await tasks.ListEventsAsync(first.Id, Ct));
    }

    [Theory]
    [InlineData(TaskSource.Manual, "acme/orders-api#1")]
    [InlineData(TaskSource.Jira, null)]
    public async Task External_reference_must_match_the_source(TaskSource source, string? externalRef)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => new TaskRepository(DataSource).AddAsync(new NewTask(_projectId, source, externalRef, "t", "d"), Ct));
    }

    [Fact]
    public async Task Lists_newest_first_in_pages_with_a_total()
    {
        var tasks = new TaskRepository(DataSource);
        for (var i = 1; i <= 25; i++)
        {
            await tasks.AddAsync(new NewTask(_projectId, TaskSource.Manual, null, $"Task {i}", "d"), Ct);
        }

        var first = await tasks.ListAsync(new TaskFilter(), 0, 20, Ct);
        var second = await tasks.ListAsync(new TaskFilter(), 20, 20, Ct);

        Assert.Equal(25, first.Total);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal("Task 25", first.Items[0].Title);
        Assert.Equal(["Task 5", "Task 4", "Task 3", "Task 2", "Task 1"], second.Items.Select(t => t.Title));
    }

    [Fact]
    public async Task Filters_by_project_and_status()
    {
        var tasks = new TaskRepository(DataSource);
        var other = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("payments"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
        var (mine, _) = await tasks.AddAsync(new NewTask(_projectId, TaskSource.Manual, null, "Mine", "d"), Ct);
        await tasks.AddAsync(new NewTask(other, TaskSource.Manual, null, "Other", "d"), Ct);
        await ExecuteAsync($"UPDATE tasks SET status = 'running' WHERE id = {mine.Id}");

        var byProject = await tasks.ListAsync(new TaskFilter(ProjectId: _projectId), 0, 20, Ct);
        var running = await tasks.ListAsync(new TaskFilter(Statuses: [FactoryTaskStatus.Running]), 0, 20, Ct);
        var waiting = await tasks.ListAsync(new TaskFilter(other, [FactoryTaskStatus.WaitingHuman]), 0, 20, Ct);

        Assert.Equal(["Mine"], byProject.Items.Select(t => t.Title));
        Assert.Equal(["Mine"], running.Items.Select(t => t.Title));
        Assert.Equal(0, waiting.Total);
    }

    [Fact]
    public async Task Events_come_back_in_order_with_their_detail()
    {
        var tasks = new TaskRepository(DataSource);
        var (task, _) = await tasks.AddAsync(new NewTask(_projectId, TaskSource.Manual, null, "t", "d"), Ct);

        await tasks.AppendEventAsync(task.Id, "admitted", EventActor.Orchestrator, cancellationToken: Ct);
        await tasks.AppendEventAsync(task.Id, "paused", EventActor.Human, detailJson: """{"by":"local"}""", cancellationToken: Ct);

        var events = await tasks.ListEventsAsync(task.Id, Ct);
        Assert.Equal(["created", "admitted", "paused"], events.Select(e => e.Kind));
        Assert.Equal("""{"by": "local"}""", events[2].DetailJson);
    }

    [Theory]
    [InlineData("UPDATE tasks SET status = 'finished'")]
    [InlineData("UPDATE tasks SET status = 'waiting_human'")]
    [InlineData("UPDATE tasks SET critic_round = -1")]
    public async Task Schema_rejects_inconsistent_task_state(string update)
    {
        await new TaskRepository(DataSource).AddAsync(new NewTask(_projectId, TaskSource.Manual, null, "t", "d"), Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(update));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}

internal static class TestData
{
    public static NewProject Project(string name) =>
        new(name, "#4f7cff", Scm.GitHub, $"https://github.com/acme/{name}", "main");
}
