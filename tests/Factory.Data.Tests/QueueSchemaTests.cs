using Factory.Domain;
using Factory.Testing;
using Npgsql;

namespace Factory.Data.Tests;

/// <summary>Constraints the Orchestrator (T-005) relies on: lease consistency and steps belonging to their task.</summary>
public sealed class QueueSchemaTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private long _taskA;
    private long _taskB;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var project = await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct);
        var tasks = new TaskRepository(DataSource);
        _taskA = (await tasks.AddAsync(new NewTask(project.Id, TaskSource.Manual, null, "A", "d"), Ct)).Task.Id;
        _taskB = (await tasks.AddAsync(new NewTask(project.Id, TaskSource.Manual, null, "B", "d"), Ct)).Task.Id;
    }

    [Theory]
    [InlineData("queued", null, null)]
    [InlineData("running", "worker-1", "now() + interval '30 seconds'")]
    [InlineData("succeeded", null, null)]
    public async Task Accepts_a_consistent_lease(string status, string? owner, string? until)
    {
        await InsertStepAsync(_taskA, status, owner, until);
    }

    [Theory]
    [InlineData("running", null, null)]
    [InlineData("running", "worker-1", null)]
    [InlineData("succeeded", "worker-1", "now()")]
    [InlineData("queued", "worker-1", null)]
    public async Task Rejects_an_inconsistent_lease(string status, string? owner, string? until)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => InsertStepAsync(_taskA, status, owner, until));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task Event_cannot_reference_a_step_of_another_task()
    {
        var stepOfB = await InsertStepAsync(_taskB, "queued", null, null);
        var tasks = new TaskRepository(DataSource);

        await tasks.AppendEventAsync(_taskB, "step_queued", EventActor.Orchestrator, stepOfB, cancellationToken: Ct);
        var error = await Assert.ThrowsAsync<PostgresException>(
            () => tasks.AppendEventAsync(_taskA, "step_queued", EventActor.Orchestrator, stepOfB, cancellationToken: Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    [Fact]
    public async Task Event_for_a_missing_task_is_rejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new TaskRepository(DataSource).AppendEventAsync(404, "x", EventActor.System, cancellationToken: Ct));
    }

    private async Task<long> InsertStepAsync(long taskId, string status, string? owner, string? until)
    {
        await using var command = DataSource.CreateCommand(
            $"""
            INSERT INTO step_runs (task_id, kind, name, executor, status, lease_owner, lease_until)
            VALUES (@task_id, 'implement', 'Implement', 'claude', @status, @owner, {until ?? "NULL"})
            RETURNING id
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("owner", (object?)owner ?? DBNull.Value);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
