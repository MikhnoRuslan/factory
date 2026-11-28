using System.Globalization;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Factory.Testing;

/// <summary>
/// One PostgreSQL container per test assembly run; every test gets its own empty database in it. Register it in the
/// test assembly with <c>[assembly: AssemblyFixture(typeof(PostgresFixture))]</c>.
/// Containers carry the <c>factory.tests</c> label, so leftovers are removed by label, never by prune.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string ContainerLabel = "factory.tests";

    private PostgreSqlContainer? _container;
    private int _databases;

    public async ValueTask InitializeAsync()
    {
        PodmanOnWindows.Configure();

        _container = new PostgreSqlBuilder("docker.io/library/postgres:17-alpine")
            .WithLabel(ContainerLabel, "true")
            .Build();

        await _container.StartAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = "test_" + Interlocked.Increment(ref _databases).ToString(CultureInfo.InvariantCulture);
        var admin = _container!.GetConnectionString();

        await using (var dataSource = NpgsqlDataSource.Create(admin))
        await using (var command = dataSource.CreateCommand($"CREATE DATABASE {name}"))
        {
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        return new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

/// <summary>
/// Testcontainers talks to the Docker API. On a Windows machine with Podman (the factory's container engine) point it
/// at the Podman machine pipe and switch off Ryuk, which Podman does not run (PoC-4). Explicit settings win.
/// </summary>
internal static class PodmanOnWindows
{
    public static void Configure()
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("DOCKER_HOST") is null)
        {
            Environment.SetEnvironmentVariable("DOCKER_HOST", "npipe://./pipe/podman-machine-default");
        }

        var host = Environment.GetEnvironmentVariable("DOCKER_HOST") ?? "";
        if (host.Contains("podman", StringComparison.OrdinalIgnoreCase)
            && Environment.GetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED") is null)
        {
            Environment.SetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED", "true");
        }
    }
}
