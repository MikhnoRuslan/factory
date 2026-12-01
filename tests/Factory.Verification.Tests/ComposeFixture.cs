using System.Diagnostics;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Verification.Tests;

/// <summary>
/// A project the way projects are usually written (PoC-2): its test compose file pins <c>container_name</c>, a host
/// port and a volume name, and mounts an init script by a relative path. Each "task" gets its own copy of the
/// repository as its worktree. Needs the container engine with compose (<c>FACTORY_CONTAINER_ENGINE</c>, default
/// podman). They take minutes on a Podman machine, so they run only with <c>FACTORY_COMPOSE_TESTS=1</c>.
/// </summary>
public sealed class ComposeFixture : IAsyncDisposable
{
    public const string Compose = """
        services:
          db:
            image: docker.io/library/postgres:17-alpine
            container_name: orders-db
            environment:
              POSTGRES_PASSWORD: test
            ports: ["55433:5432"]
            volumes:
              - ./db/init:/docker-entrypoint-initdb.d:ro
              - data:/var/lib/postgresql/data
            healthcheck:
              test: ["CMD-SHELL", "pg_isready -h 127.0.0.1 -U postgres"]
              interval: 1s
              timeout: 3s
              retries: 60
        volumes:
          data:
            name: orders-data
        """;

    private static readonly Lazy<string?> Unavailable = new(Probe);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-compose-" + Guid.NewGuid().ToString("N")[..8]);

    public static string Engine => Environment.GetEnvironmentVariable("FACTORY_CONTAINER_ENGINE") ?? "podman";

    public ComposeFixture()
    {
        // Its own instance: a factory running on this machine, or another test run, never touches these services.
        Options = new VerificationOptions { Instance = "t" + Guid.NewGuid().ToString("N")[..8], ContainerCommand = Engine };
        Services = new TestServices(Options, NullLogger<TestServices>.Instance);
    }

    public VerificationOptions Options { get; }

    public TestServices Services { get; }

    public string Project(long taskId) => Services.ProjectName(taskId);

    /// <summary>Skips the test when the engine cannot run compose here.</summary>
    public static void SkipUnlessAvailable() => Assert.SkipWhen(Unavailable.Value is not null, Unavailable.Value ?? "");

    /// <summary>A worktree of the project for a task, with the compose file and the init script.</summary>
    public TaskWorkspace Task(long taskId, string compose = Compose)
    {
        var path = Path.Combine(_root, taskId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(Path.Combine(path, "db", "init"));
        File.WriteAllText(Path.Combine(path, "docker-compose.test.yml"), compose);
        File.WriteAllText(Path.Combine(path, "db", "init", "seed.sql"), "CREATE TABLE seeded (id int);\n");
        return new TaskWorkspace(1, taskId, path, $"factory/{taskId}", new string('0', 40));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var directory in Unavailable.Value is null && Directory.Exists(_root) ? Directory.EnumerateDirectories(_root) : [])
        {
            if (long.TryParse(Path.GetFileName(directory), out var taskId))
            {
                await Services.StopAsync(Project(taskId));
            }
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }
    }

    private static string? Probe()
    {
        if (Environment.GetEnvironmentVariable("FACTORY_COMPOSE_TESTS") != "1")
        {
            return "Set FACTORY_COMPOSE_TESTS=1 to run the tests with containers.";
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(Engine, "compose version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(60_000);
            return process.ExitCode == 0 ? null : $"'{Engine} compose' is not available.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return $"'{Engine}' is not installed.";
        }
    }
}
