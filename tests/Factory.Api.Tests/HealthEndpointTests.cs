using System.Net;
using Factory.Testing;
using Npgsql;

namespace Factory.Api.Tests;

public sealed class HealthEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Liveness_does_not_need_the_database()
    {
        await using var app = new FactoryAppFactory("Host=127.0.0.1;Port=1;Timeout=1");
        using var client = app.CreateClient();

        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Readiness_fails_without_the_database()
    {
        await using var app = new FactoryAppFactory("Host=127.0.0.1;Port=1;Timeout=1");
        using var client = app.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}

/// <summary>Only this class needs a container, so the other API tests run without a container engine.</summary>
public sealed class StartupMigrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Start_migrates_an_empty_database_and_becomes_ready()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var app = new FactoryAppFactory(connectionString, migrate: true);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = NpgsqlDataSource.Create(connectionString);
        await using var count = db.CreateCommand("SELECT count(*) FROM schema_migrations");
        Assert.True((long)(await count.ExecuteScalarAsync(Ct))! > 0);
    }
}
