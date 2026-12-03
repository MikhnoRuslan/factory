using Factory.Domain;
using Factory.Domain.Profiles;
using Npgsql;

namespace Factory.Verification.Tests;

/// <summary>
/// Test services on the real container engine (T-015): two tasks of one project side by side, nothing left after,
/// a failing service reported with its logs, leftovers of ended tasks cleaned up.
/// </summary>
public sealed class TestServicesTests
{
    private static readonly ServicesSettings Settings = new()
    {
        File = "docker-compose.test.yml",
        Env = new Dictionary<string, string> { ["TEST_PG"] = "Host=127.0.0.1;Port={db:5432};Username=postgres;Password=test;Database=postgres" },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_tasks_of_one_project_run_their_own_services_side_by_side_and_leave_nothing()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var (a, b) = (compose.Task(910_001), compose.Task(910_002));

        var started = await Task.WhenAll(
            compose.Services.StartAsync(a, Settings, compose.Project(a.TaskId), Ct),
            compose.Services.StartAsync(b, Settings, compose.Project(b.TaskId), Ct));
        var (first, second) = (started[0], started[1]);
        try
        {
            Assert.NotEqual(first.Endpoints.Single().HostPort, second.Endpoints.Single().HostPort);
            Assert.DoesNotContain("{db:5432}", first.Variables["TEST_PG"], StringComparison.Ordinal);

            // The init script came through the rewritten relative path; each task writes only into its own database.
            await ExecuteAsync(first.Variables["TEST_PG"], "INSERT INTO seeded VALUES (1)");
            Assert.Equal(1L, await ScalarAsync(first.Variables["TEST_PG"], "SELECT count(*) FROM seeded"));
            Assert.Equal(0L, await ScalarAsync(second.Variables["TEST_PG"], "SELECT count(*) FROM seeded"));
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }

        Assert.Empty(await compose.Services.FindAsync(first.Project, Ct));
        Assert.Empty(await compose.Services.FindAsync(second.Project, Ct));
    }

    [Fact]
    public async Task Service_that_crashes_is_reported_with_its_logs_and_removed()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var task = compose.Task(910_003, ComposeFixture.Compose.Replace("POSTGRES_PASSWORD: test", "PGDATA: /var/lib/postgresql/data", StringComparison.Ordinal));
        var project = compose.Project(task.TaskId);

        var error = await Assert.ThrowsAsync<EnvironmentException>(() => compose.Services.StartAsync(task, Settings, project, Ct));

        Assert.Contains("'db' exited", error.Message, StringComparison.Ordinal);
        Assert.Contains("POSTGRES_PASSWORD", error.Message, StringComparison.Ordinal);
        Assert.Empty(await compose.Services.FindAsync(project, Ct));
    }

    [Fact]
    public async Task Services_of_ended_tasks_are_stopped_and_running_ones_kept()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var ended = compose.Task(910_004);
        var running = compose.Task(910_005);
        await using var endedServices = await compose.Services.StartAsync(ended, Settings, compose.Project(ended.TaskId), Ct);
        await using var runningServices = await compose.Services.StartAsync(running, Settings, compose.Project(running.TaskId), Ct);

        // Other test classes may have services up right now: only task 910004 is reported as ended.
        var stopped = await compose.Services.RemoveEndedAsync(
            (ids, _) => Task.FromResult<IReadOnlyDictionary<long, FactoryTaskStatus>>(
                ids.ToDictionary(id => id, id => id == ended.TaskId ? FactoryTaskStatus.Cancelled : FactoryTaskStatus.Running)),
            cancellationToken: Ct);

        Assert.Equal([endedServices.Project], stopped);
        Assert.Empty(await compose.Services.FindAsync(endedServices.Project, Ct));
        Assert.Equal(1L, await ScalarAsync(runningServices.Variables["TEST_PG"], "SELECT 1"));
    }

    [Fact]
    public async Task Image_the_compose_file_builds_belongs_to_the_task_and_is_removed_with_it()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var built = ComposeFixture.Compose.Replace(
            "image: docker.io/library/postgres:17-alpine",
            "image: orders-db:test\n    build: ./db",
            StringComparison.Ordinal);
        var task = compose.Task(910_008, built);
        await File.WriteAllTextAsync(Path.Combine(task.Path, "db", "Dockerfile"), "FROM docker.io/library/postgres:17-alpine\nCOPY init/seed.sql /docker-entrypoint-initdb.d/\n", Ct);
        var project = compose.Project(task.TaskId);

        await using (var services = await compose.Services.StartAsync(task, Settings, project, Ct))
        {
            Assert.Contains(await compose.Services.FindAsync(project, Ct), found => found.StartsWith("image ", StringComparison.Ordinal));
            Assert.Equal(0L, await ScalarAsync(services.Variables["TEST_PG"], "SELECT count(*) FROM seeded"));
        }

        Assert.Empty(await compose.Services.FindAsync(project, Ct));
    }

    [Fact]
    public async Task Compose_file_outside_the_repository_is_refused()
    {
        await using var compose = new ComposeFixture();
        var task = compose.Task(910_006);

        var error = await Assert.ThrowsAsync<EnvironmentException>(() =>
            compose.Services.StartAsync(task, Settings with { File = "../other/compose.yml" }, compose.Project(task.TaskId), Ct));

        Assert.Contains("outside the repository", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Variables_get_the_host_ports_of_the_services()
    {
        var endpoints = new[]
        {
            new ServiceEndpoint("db", 5432, "tcp", 40001),
            new ServiceEndpoint("cache", 6379, "tcp", 40002),
            new ServiceEndpoint("dns", 53, "udp", 40003),
        };

        var variables = TestServices.ResolveVariables(
            new Dictionary<string, string> { ["PG"] = "Port={db:5432}", ["REDIS"] = "localhost:{cache:6379/tcp}", ["DNS"] = "{dns:53/udp}", ["PLAIN"] = "x" },
            endpoints);

        Assert.Equal(("Port=40001", "localhost:40002", "40003", "x"), (variables["PG"], variables["REDIS"], variables["DNS"], variables["PLAIN"]));
        var error = Assert.Throws<EnvironmentException>(() =>
            TestServices.ResolveVariables(new Dictionary<string, string> { ["PG"] = "{db:5433}" }, endpoints));
        Assert.Contains("no tcp port 5433 of service 'db'", error.Message, StringComparison.Ordinal);
        Assert.Throws<EnvironmentException>(() => TestServices.ResolveVariables(new Dictionary<string, string> { ["DNS"] = "{dns:53}" }, endpoints));
    }

    [Fact]
    public void Project_names_are_per_factory_instance_task_and_purpose()
    {
        var services = new TestServices(new VerificationOptions { Instance = "ab12" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<TestServices>.Instance);

        Assert.Equal(("factory-ab12-7", "factory-ab12-7-baseline-main"), (services.ProjectName(7), services.ProjectName(7, "Baseline main")));
        Assert.Throws<ArgumentException>(() => new VerificationOptions { Instance = "Bad-Id" });
        Assert.Equal(VerificationOptions.InstanceOf("C:/data/factory"), VerificationOptions.InstanceOf("C:/data/factory"));
        Assert.NotEqual(VerificationOptions.InstanceOf("C:/data/factory"), VerificationOptions.InstanceOf("C:/data/factory-2"));
    }

    [Fact]
    public async Task Project_of_another_factory_instance_is_not_started()
    {
        await using var compose = new ComposeFixture();

        await Assert.ThrowsAsync<ArgumentException>(() => compose.Services.StartAsync(compose.Task(910_007), Settings, "factory-other-910007", Ct));
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is int number ? (long)number : value;
    }
}
