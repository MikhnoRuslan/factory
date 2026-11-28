namespace Isolation.Poc;

/// <summary>
/// A tiny project the way people usually write it: a compose file with a fixed container name and a fixed host
/// port, and an integration test that inserts 100 rows tagged with its task id and expects to see exactly those.
/// </summary>
public static class FixtureRepo
{
    public const int FixedHostPort = 55433;

    public static async Task<string> CreateAsync(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Fixture.Tests"));
        await File.WriteAllTextAsync(Path.Combine(root, "docker-compose.test.yml"),
            $"""
             services:
               db:
                 image: docker.io/library/postgres:17
                 container_name: fixture-db
                 environment:
                   POSTGRES_PASSWORD: test
                 ports:
                   - "{FixedHostPort}:5432"
             """);
        await File.WriteAllTextAsync(Path.Combine(root, "Fixture.Tests", "Fixture.Tests.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                <PackageReference Include="Npgsql" Version="11.0.0" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Fixture.Tests", "StorageTests.cs"),
            """
            using Npgsql;
            using Xunit;

            public class StorageTests
            {
                [Fact]
                public async Task Rows_belong_only_to_this_task()
                {
                    var cs = Environment.GetEnvironmentVariable("TEST_PG") ?? throw new InvalidOperationException("TEST_PG not set");
                    var task = Environment.GetEnvironmentVariable("TASK_ID") ?? "local";
                    await using var conn = new NpgsqlConnection(cs);
                    await conn.OpenAsync();
                    await using (var create = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS items (id serial PRIMARY KEY, task text NOT NULL)", conn))
                    {
                        await create.ExecuteNonQueryAsync();
                    }

                    for (var i = 0; i < 100; i++)
                    {
                        await using var insert = new NpgsqlCommand("INSERT INTO items (task) VALUES (@t)", conn);
                        insert.Parameters.AddWithValue("t", task);
                        await insert.ExecuteNonQueryAsync();
                        await Task.Delay(20);
                    }

                    await using var foreign = new NpgsqlCommand("SELECT count(*) FROM items WHERE task <> @t", conn);
                    foreign.Parameters.AddWithValue("t", task);
                    Assert.Equal(0L, (long)(await foreign.ExecuteScalarAsync())!);
                }
            }
            """);

        await Cli.Git(root, "init", "-q", "-b", "main");
        await Cli.Git(root, "add", "-A");
        await Cli.Git(root, "-c", "user.name=poc", "-c", "user.email=poc@local", "commit", "-qm", "init");
        return root;
    }
}
