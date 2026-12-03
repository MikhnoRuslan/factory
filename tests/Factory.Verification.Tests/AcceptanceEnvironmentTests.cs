using Factory.Domain.Profiles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Verification.Tests;

/// <summary>Restore, build and test services together: what the gates get, and what a failed build leaves behind.</summary>
public sealed class AcceptanceEnvironmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A command that writes a variable of its environment into a file, in the shell of this OS.</summary>
    private static string Dump(string variable, string file) =>
        OperatingSystem.IsWindows() ? $"Set-Content -Path {file} -Value \"[$env:{variable}]\"" : $"echo \"[${variable}]\" > {file}";

    private static string Fail => OperatingSystem.IsWindows() ? "Write-Output 'error CS1002: ; expected'; exit 3" : "echo 'error CS1002: ; expected'; exit 3";

    [Fact]
    public void Podman_pipe_becomes_the_npipe_endpoint_testcontainers_accepts() =>
        Assert.Equal("npipe://./pipe/podman-machine-default", AcceptanceEnvironment.PipeUri(@"\\.\pipe\podman-machine-default"));

    [Fact]
    public async Task Commands_run_in_the_worktree_without_the_factorys_secrets()
    {
        await using var compose = new ComposeFixture();
        var task = compose.Task(920_001);
        var environment = new AcceptanceEnvironment(
            compose.Options with { DockerHost = "npipe:////./pipe/test" }, compose.Services, NullLogger<AcceptanceEnvironment>.Instance);
        Environment.SetEnvironmentVariable("Factory__Scm__GitHub__Token", "secret");
        Environment.SetEnvironmentVariable("CUSTOMCONNSTR_FactoryDb", "secret");
        try
        {
            await using var prepared = await environment.PrepareAsync(
                task,
                new EnvironmentSettings
                {
                    Restore = Dump("CI", "restore.txt"),
                    Build = $"{Dump("Factory__Scm__GitHub__Token", "token.txt")}; {Dump("CUSTOMCONNSTR_FactoryDb", "db.txt")}; {Dump("DOCKER_HOST", "docker.txt")}",
                },
                compose.Project(task.TaskId),
                Ct);

            Assert.Equal(PreparationStatus.Ready, prepared.Status);
            Assert.Equal("[true]", Read(task.Path, "restore.txt"));
            Assert.Equal(("[]", "[]"), (Read(task.Path, "token.txt"), Read(task.Path, "db.txt")));
            Assert.Equal("[npipe:////./pipe/test]", Read(task.Path, "docker.txt"));
            Assert.Equal("true", prepared.Variables["TESTCONTAINERS_RYUK_DISABLED"]);
            Assert.Null(prepared.Services);

            // A caller's own variables do not bring the secrets back.
            var run = await environment.RunAsync(task, Dump("Factory__Scm__GitHub__Token", "again.txt"), new Dictionary<string, string?>(), TimeSpan.FromMinutes(1), Ct);
            Assert.True(run.Succeeded);
            Assert.Equal("[]", Read(task.Path, "again.txt"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("Factory__Scm__GitHub__Token", null);
            Environment.SetEnvironmentVariable("CUSTOMCONNSTR_FactoryDb", null);
        }
    }

    [Fact]
    public async Task Failed_build_stops_preparation_with_its_output_and_leaves_no_services()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var task = compose.Task(920_002);
        var environment = new AcceptanceEnvironment(compose.Options, compose.Services, NullLogger<AcceptanceEnvironment>.Instance);
        var project = compose.Project(task.TaskId);

        await using var prepared = await environment.PrepareAsync(
            task,
            new EnvironmentSettings { Restore = Dump("CI", "restore.txt"), Build = Fail, Services = new ServicesSettings { File = "docker-compose.test.yml" } },
            project,
            Ct);

        Assert.Equal(PreparationStatus.BuildFailed, prepared.Status);
        var build = Assert.Single(prepared.Build);
        Assert.Equal((false, 3), (build.Succeeded, build.ExitCode));
        Assert.Contains("CS1002", build.Output, StringComparison.Ordinal);
        Assert.Null(prepared.Services);
        Assert.Empty(await compose.Services.FindAsync(project, Ct));
    }

    [Fact]
    public async Task Cancelled_preparation_leaves_no_services()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var task = compose.Task(920_005);
        var environment = new AcceptanceEnvironment(compose.Options, compose.Services, NullLogger<AcceptanceEnvironment>.Instance);
        var project = compose.Project(task.TaskId);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // The build outlives the cancellation; the services are starting meanwhile.
        var sleep = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 120" : "sleep 120";
        var preparing = environment.PrepareAsync(
            task,
            new EnvironmentSettings { Restore = Dump("CI", "restore.txt"), Build = sleep, Services = new ServicesSettings { File = "docker-compose.test.yml" } },
            project,
            cancel.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (await preparing).DisposeAsync());
        Assert.Empty(await compose.Services.FindAsync(project, Ct));
    }

    [Fact]
    public async Task Ready_environment_gives_the_tests_the_services_addresses()
    {
        ComposeFixture.SkipUnlessAvailable();
        await using var compose = new ComposeFixture();
        var task = compose.Task(920_003);
        var environment = new AcceptanceEnvironment(compose.Options, compose.Services, NullLogger<AcceptanceEnvironment>.Instance);
        var services = new ServicesSettings { File = "docker-compose.test.yml", Env = new Dictionary<string, string> { ["TEST_PG_PORT"] = "{db:5432}" } };
        var project = compose.Project(task.TaskId);

        await using (var prepared = await environment.PrepareAsync(task, new EnvironmentSettings { Restore = Dump("CI", "r.txt"), Build = Dump("CI", "b.txt"), Services = services }, project, Ct))
        {
            Assert.Equal(PreparationStatus.Ready, prepared.Status);
            Assert.Equal(prepared.Services!.Endpoints.Single().HostPort.ToString(System.Globalization.CultureInfo.InvariantCulture), prepared.Variables["TEST_PG_PORT"]);
            Assert.NotEmpty(await compose.Services.FindAsync(project, Ct));
        }

        Assert.Empty(await compose.Services.FindAsync(project, Ct));
    }

    [Fact]
    public async Task Repository_without_a_known_stack_or_build_command_is_not_configured()
    {
        await using var compose = new ComposeFixture();
        var environment = new AcceptanceEnvironment(compose.Options, compose.Services, NullLogger<AcceptanceEnvironment>.Instance);

        await using var prepared = await environment.PrepareAsync(compose.Task(920_004), null, compose.Project(920_004), Ct);

        Assert.Equal(PreparationStatus.NotConfigured, prepared.Status);
        Assert.Contains("environment.build", prepared.Error, StringComparison.Ordinal);
    }

    private static string Read(string directory, string file) => File.ReadAllText(Path.Combine(directory, file)).Trim();
}
