using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Microsoft.Extensions.Logging;

namespace Factory.Verification;

public sealed partial record VerificationOptions
{
    /// <summary>
    /// This factory among others that share the container engine (a second installation, a test run): it is part of
    /// every compose project name and label, so one never stops another's services. Lowercase letters and digits.
    /// </summary>
    public required string Instance
    {
        get;
        init => field = InstancePattern().IsMatch(value) ? value : throw new ArgumentException($"'{value}' is not a factory instance id (1-12 lowercase letters and digits).", nameof(value));
    }

    /// <summary>The container engine: <c>podman</c>, or <c>docker</c> (ADR-0013). Compose runs as <c>&lt;engine&gt; compose</c>.</summary>
    public string ContainerCommand { get; init; } = "podman";

    /// <summary>Restore and build commands run through it; <c>pwsh</c> on Windows, <c>/bin/sh</c> elsewhere.</summary>
    public string Shell { get; init; } = OperatingSystem.IsWindows() ? "pwsh" : "/bin/sh";

    /// <summary>
    /// What Testcontainers in the project's tests connect to. Empty: with Podman the factory asks Podman for its API
    /// socket (the machine's named pipe on Windows); with Docker the tests use Docker's own default.
    /// </summary>
    public string? DockerHost { get; init; }

    public TimeSpan RestoreTimeout { get; init; } = TimeSpan.FromMinutes(20);

    public TimeSpan BuildTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Building images, pulling them and starting containers.</summary>
    public TimeSpan ServicesUpTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Waiting for started services to become healthy or to accept connections.</summary>
    public TimeSpan ServicesReadyTimeout { get; init; } = TimeSpan.FromMinutes(3);

    public TimeSpan EngineCommandTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Unit, property and lint gates.</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>Integration tests took 19 minutes on a real project (PoC-4).</summary>
    public TimeSpan IntegrationTimeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Stryker on one project took about 3 minutes (PoC-4); a solution takes longer.</summary>
    public TimeSpan MutationTimeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Images and limits of the security scanners (T-017).</summary>
    public Gates.ScannerOptions Scanners { get; init; } = new();

    /// <summary>How long a task waits for another one computing the baseline of the same base commit.</summary>
    public TimeSpan BaselineLockTimeout { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Holds the baseline cache (<c>baselines/</c>).</summary>
    public string? DataDirectory { get; init; }

    /// <summary>A stable instance id for an installation: derived from its data folder.</summary>
    public static string InstanceOf(string dataDirectory) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory).ToLowerInvariant())))[..8];

    [GeneratedRegex("^[a-z0-9]{1,12}$")]
    private static partial Regex InstancePattern();
}

/// <summary>A published port of a running service: the container port and the host port on 127.0.0.1 it got.</summary>
public sealed record ServiceEndpoint(string Service, int ContainerPort, string Protocol, int HostPort);

/// <summary>A task's test services, up and ready. Disposing stops them and removes everything they created.</summary>
public sealed class RunningServices(TestServices owner, string project, IReadOnlyList<ServiceEndpoint> endpoints, IReadOnlyDictionary<string, string> variables) : IAsyncDisposable
{
    private int _disposed;

    public string Project { get; } = project;

    public IReadOnlyList<ServiceEndpoint> Endpoints { get; } = endpoints;

    /// <summary>The profile's <c>services.env</c> with every <c>{service:port}</c> replaced by the host port.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; } = variables;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await owner.StopAsync(Project, CancellationToken.None);
        }
    }
}

/// <summary>
/// Test services of a task as its own compose project (ADR-0013, PoC-2): the project's compose file is never run as
/// is, only the copy from <see cref="ComposeRewriter"/>. Success is judged by the containers themselves, not by the
/// exit code of compose (podman-compose returns 0 when a container fails). Teardown removes only what belongs to the
/// project: containers with their anonymous volumes, its pod, networks, volumes and the images it built.
/// </summary>
public sealed partial class TestServices(VerificationOptions options, ILogger<TestServices> logger)
{
    /// <summary>Labels every service and built image of the factory carries; the janitor finds leftovers by them.</summary>
    public const string TaskLabel = "io.dark-factory.task";

    public const string InstanceLabel = "io.dark-factory.instance";

    public const string ProjectLabelOfImages = "io.dark-factory.project";

    /// <summary>
    /// Docker Compose sets it on containers, networks and volumes, and podman-compose sets it next to its own
    /// <c>io.podman.compose.project</c>: one label finds a project's objects with either provider.
    /// </summary>
    private const string ProjectLabel = "com.docker.compose.project";

    private static readonly string[] ServiceLabels = ["com.docker.compose.service", "io.podman.compose.service"];

    /// <summary>Compose settings of the factory's own process that must not change what a task's compose file starts.</summary>
    private static readonly string[] ComposeVariables = ["COMPOSE_PROFILES", "COMPOSE_FILE", "COMPOSE_PROJECT_NAME", "COMPOSE_PATH_SEPARATOR"];

    private bool IsDocker => Path.GetFileNameWithoutExtension(options.ContainerCommand).Equals("docker", StringComparison.OrdinalIgnoreCase);

    private string Prefix => $"factory-{options.Instance}-";

    /// <summary>
    /// <c>factory-&lt;instance&gt;-&lt;task&gt;</c>, or with <c>-&lt;purpose&gt;</c> for another run of the same task
    /// (a baseline).
    /// </summary>
    public string ProjectName(long taskId, string? purpose = null) =>
        purpose is null
            ? Prefix + taskId.ToString(CultureInfo.InvariantCulture)
            : $"{Prefix}{taskId.ToString(CultureInfo.InvariantCulture)}-{PurposePattern().Replace(purpose.ToLowerInvariant(), "-").Trim('-')}";

    /// <summary>
    /// Starts the services of <paramref name="settings"/> in the task's worktree and waits until they are ready.
    /// Leftovers of an earlier run of the same project are removed first. On failure nothing is left running.
    /// </summary>
    public Task<RunningServices> StartAsync(TaskWorkspace workspace, ServicesSettings settings, string project, CancellationToken cancellationToken = default) =>
        StartAsync(workspace, settings, project, null, cancellationToken);

    /// <summary>The same, with the project's variables (T-045) there for <c>${...}</c> in the compose file.</summary>
    public async Task<RunningServices> StartAsync(
        TaskWorkspace workspace, ServicesSettings settings, string project, IReadOnlyDictionary<string, string>? projectVariables,
        CancellationToken cancellationToken = default)
    {
        if (ProjectPattern().Match(project).Groups["project"].Value != project || !project.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{project}' is not a compose project of this factory; use ProjectName.", nameof(project));
        }

        var file = settings.File ?? throw new EnvironmentException("environment.services has no 'file'.");
        var source = Path.GetFullPath(Path.Combine(workspace.Path, file));
        var root = Path.GetFullPath(workspace.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!source.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new EnvironmentException($"The compose file '{file}' is outside the repository.");
        }

        if (!File.Exists(source))
        {
            throw new EnvironmentException($"The compose file '{file}' does not exist in the repository.");
        }

        var directory = Path.GetDirectoryName(source)!;
        var labels = new Dictionary<string, string>
        {
            [TaskLabel] = workspace.TaskId.ToString(CultureInfo.InvariantCulture),
            [InstanceLabel] = options.Instance,
            [ProjectLabelOfImages] = project,
        };
        var compose = ComposeRewriter.Rewrite(await File.ReadAllTextAsync(source, cancellationToken), directory, project, labels);
        var copy = Path.Combine(workspace.Path, WorkspaceManager.RunFolder, "compose.yml");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        await File.WriteAllTextAsync(copy, compose.Yaml, cancellationToken);

        await StopAsync(project, cancellationToken);
        try
        {
            // Variables of the project's .env next to its compose file, as compose would read them there.
            var envFile = Path.Combine(directory, ".env");
            string[] global = File.Exists(envFile) ? ["-p", project, "--env-file", envFile, "-f", copy] : ["-p", project, "-f", copy];
            // The project's variables (T-045) are there for ${...} in the compose file.
            var up = await EngineAsync(workspace.Path, ["compose", .. global, "up", "-d", "--build"], options.ServicesUpTimeout, cancellationToken, extra: projectVariables);
            if (up.Outcome.NotStarted || up.Outcome.TimedOut)
            {
                throw new EnvironmentException($"compose up did not finish: {up.Text}");
            }

            var endpoints = await WaitUntilReadyAsync(project, compose.Services, up, cancellationToken);
            var variables = ResolveVariables(settings.Env, endpoints);
            LogStarted(project, endpoints.Count);
            return new RunningServices(this, project, endpoints, variables);
        }
        catch
        {
            await StopAsync(project, CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Removes the project's containers (with their anonymous volumes), pod, networks, volumes and built images;
    /// returns what is still there afterwards, normally nothing. Networks and volumes are removed without force: one a
    /// container of someone else uses stays and is reported. Kinds that had nothing are not asked again (each engine
    /// call costs seconds on a Podman machine).
    /// </summary>
    public async Task<IReadOnlyList<string>> StopAsync(string project, CancellationToken cancellationToken = default)
    {
        var left = new List<string>();
        foreach (var kind in Kinds())
        {
            var ids = await ListAsync(kind, project, cancellationToken);
            if (ids.Count == 0)
            {
                continue;
            }

            await EngineAsync(".", [.. kind.Remove, .. ids], options.EngineCommandTimeout, cancellationToken, check: false);
            left.AddRange((await ListAsync(kind, project, cancellationToken)).Select(id => $"{kind.Name} {id}"));
        }

        if (left.Count > 0)
        {
            LogLeftovers(project, string.Join(", ", left));
        }

        return left;
    }

    /// <summary>What the project has on the engine right now, without changing anything.</summary>
    public async Task<IReadOnlyList<string>> FindAsync(string project, CancellationToken cancellationToken = default)
    {
        var found = new List<string>();
        foreach (var kind in Kinds())
        {
            found.AddRange((await ListAsync(kind, project, cancellationToken)).Select(id => $"{kind.Name} {id}"));
        }

        return found;
    }

    /// <summary>
    /// Stops the services of this factory's tasks that ended or no longer exist (a worker that died in the middle of
    /// acceptance leaves them running). Returns the projects it cleaned up completely.
    /// </summary>
    /// <param name="checking">
    /// The projects whose readiness check runs now (T-035): their <c>-readiness</c> services are kept, those of the
    /// others are stopped. Asked after the services were found, so a check that started meanwhile is seen running.
    /// </param>
    public async Task<IReadOnlyList<string>> RemoveEndedAsync(
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyDictionary<long, FactoryTaskStatus>>> statuses,
        Func<CancellationToken, Task<IReadOnlySet<long>>>? checking = null,
        CancellationToken cancellationToken = default)
    {
        var projects = new HashSet<string>(StringComparer.Ordinal);

        var containers = await EngineLinesAsync(["ps", "-a", "-q", "--filter", $"label={InstanceLabel}={options.Instance}"], cancellationToken);
        foreach (var container in await InspectAsync(containers, cancellationToken))
        {
            if (container.LabelValues.GetValueOrDefault(ProjectLabel) is { } project)
            {
                projects.Add(project);
            }
        }

        // Objects left without containers (an interrupted teardown): pods, networks and volumes carry the project in
        // their names, images in their labels.
        var names = new List<string>();
        if (!IsDocker)
        {
            names.AddRange((await EngineLinesAsync(["pod", "ps", "--format", "{{.Name}}", "--filter", $"name=^pod_{Prefix}"], cancellationToken)).Select(n => n["pod_".Length..]));
        }

        names.AddRange(await EngineLinesAsync(["network", "ls", "--format", "{{.Name}}", "--filter", $"name=^{Prefix}"], cancellationToken));
        names.AddRange(await EngineLinesAsync(["volume", "ls", "--format", "{{.Name}}", "--filter", $"name=^{Prefix}"], cancellationToken));
        foreach (var name in names)
        {
            var match = ProjectPattern().Match(name);
            if (match.Success && name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                projects.Add(match.Groups["project"].Value);
            }
        }

        foreach (var image in await EngineLinesAsync(["images", "--format", "{{.ID}}", "--filter", $"label={InstanceLabel}={options.Instance}"], cancellationToken))
        {
            var project = (await EngineAsync(".", ["image", "inspect", "--format", $"{{{{index .Config.Labels \"{ProjectLabelOfImages}\"}}}}", image], options.EngineCommandTimeout, cancellationToken, check: false)).Output.Trim();
            if (project.StartsWith(Prefix, StringComparison.Ordinal))
            {
                projects.Add(project);
            }
        }

        var tasks = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var match = ProjectPattern().Match(project);
            if (match.Success && match.Groups["project"].Value == project)
            {
                tasks[project] = long.Parse(match.Groups["task"].Value, CultureInfo.InvariantCulture);
            }
        }

        if (tasks.Count == 0)
        {
            return [];
        }

        // A readiness check names its services after the project, not a task: those never look at task statuses.
        bool Readiness(string project) => project.EndsWith("-readiness", StringComparison.Ordinal);
        var known = await statuses([.. tasks.Where(t => !Readiness(t.Key)).Select(t => t.Value).Distinct()], cancellationToken);
        var running = tasks.Keys.Any(Readiness) && checking is not null ? await checking(cancellationToken) : new HashSet<long>();
        var cleaned = new List<string>();
        foreach (var (project, id) in tasks)
        {
            var ended = Readiness(project)
                ? !running.Contains(id)
                : !known.TryGetValue(id, out var status) || status is FactoryTaskStatus.Done or FactoryTaskStatus.Stopped or FactoryTaskStatus.Cancelled;
            if (ended && (await StopAsync(project, cancellationToken)).Count == 0)
            {
                cleaned.Add(project);
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Replaces <c>{service:port}</c> (tcp) and <c>{service:port/udp}</c> in the profile's variables with the host port
    /// the service's container port got.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResolveVariables(IReadOnlyDictionary<string, string> templates, IReadOnlyList<ServiceEndpoint> endpoints)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, template) in templates)
        {
            result[name] = Placeholder().Replace(template, match =>
            {
                var service = match.Groups["service"].Value;
                var port = int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture);
                var protocol = match.Groups["protocol"].Success ? match.Groups["protocol"].Value : "tcp";
                var endpoint = endpoints.FirstOrDefault(e => e.Service == service && e.ContainerPort == port && e.Protocol == protocol)
                    ?? throw new EnvironmentException($"services.env.{name} refers to {match.Value}, but the compose file publishes no {protocol} port {port} of service '{service}'.");
                return endpoint.HostPort.ToString(CultureInfo.InvariantCulture);
            });
        }

        return result;
    }

    private async Task<IReadOnlyList<ServiceEndpoint>> WaitUntilReadyAsync(string project, IReadOnlyList<ComposeService> expected, EngineResult up, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + options.ServicesReadyTimeout;
        var containerKind = Kinds()[0];
        while (true)
        {
            var containers = await InspectAsync(await ListAsync(containerKind, project, cancellationToken), cancellationToken);
            if (containers.Count == 0 && up.Outcome.ExitCode != 0)
            {
                throw new EnvironmentException($"compose up failed with exit code {up.Outcome.ExitCode}:\n{up.Text}");
            }

            var problems = new List<string>();
            var endpoints = new List<ServiceEndpoint>();
            foreach (var service in expected)
            {
                // Every replica counts.
                var replicas = containers.Where(c => ServiceLabels.Any(l => c.LabelValues.GetValueOrDefault(l) == service.Name)).ToList();
                if (replicas.Count == 0)
                {
                    problems.Add($"'{service.Name}' has no container");
                    continue;
                }

                foreach (var container in replicas)
                {
                    if (container.RunState == "exited" && (container.Exit != 0 || service.Ports.Count > 0))
                    {
                        // Not going to get better: a crashed service, or one that should keep running.
                        var logs = await EngineAsync(".", ["logs", "--tail", "20", container.ContainerId], options.EngineCommandTimeout, cancellationToken, check: false);
                        throw new EnvironmentException($"Service '{service.Name}' exited with code {container.Exit}. Last log lines:\n{logs.Text}");
                    }

                    if (container.HealthStatus == "unhealthy")
                    {
                        throw new EnvironmentException($"Service '{service.Name}' is unhealthy.");
                    }

                    var ready = container.RunState == "exited"
                        || (container.RunState == "running" && (container.HealthStatus is null ? await PortsOpenAsync(service, container, cancellationToken) : container.HealthStatus == "healthy"));
                    if (!ready)
                    {
                        problems.Add($"'{service.Name}' is {container.HealthStatus ?? container.RunState}");
                    }
                }

                // Variables point at the first replica.
                foreach (var port in service.Ports)
                {
                    if (replicas[0].HostPorts.TryGetValue($"{port.Port.ToString(CultureInfo.InvariantCulture)}/{port.Protocol}", out var hostPort))
                    {
                        endpoints.Add(new ServiceEndpoint(service.Name, port.Port, port.Protocol, hostPort));
                    }
                    else
                    {
                        problems.Add($"'{service.Name}' has not published port {port.Port}/{port.Protocol}");
                    }
                }
            }

            if (problems.Count == 0)
            {
                return endpoints;
            }

            if (DateTime.UtcNow >= deadline)
            {
                var detail = containers.Count == 0 ? $"\ncompose up said:\n{up.Text}" : "";
                throw new EnvironmentException($"Test services were not ready in {options.ServicesReadyTimeout.TotalMinutes:0.#} min: {string.Join("; ", problems)}.{detail}");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private static async Task<bool> PortsOpenAsync(ComposeService service, Container container, CancellationToken cancellationToken)
    {
        foreach (var port in service.Ports.Where(p => p.Protocol == "tcp"))
        {
            if (!container.HostPorts.TryGetValue($"{port.Port.ToString(CultureInfo.InvariantCulture)}/tcp", out var hostPort))
            {
                return false;
            }

            using var client = new TcpClient();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await client.ConnectAsync("127.0.0.1", hostPort, attempt.Token);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record Kind(string Name, string[] List, string[] Remove, string Filter);

    /// <summary>The project's objects in removal order: containers first, nothing else can go while they use it.</summary>
    private List<Kind> Kinds()
    {
        var kinds = new List<Kind> { new("container", ["ps", "-a", "-q"], ["rm", "-f", "-v"], $"label={ProjectLabel}={{0}}") };
        if (!IsDocker)
        {
            // podman-compose creates its pod pod_<project> without labels: found by that exact name.
            kinds.Add(new("pod", ["pod", "ps", "-q"], ["pod", "rm", "-f"], "name=^pod_{0}$"));
        }

        kinds.Add(new("network", ["network", "ls", "-q"], ["network", "rm"], $"label={ProjectLabel}={{0}}"));
        kinds.Add(new("volume", ["volume", "ls", "-q"], ["volume", "rm"], $"label={ProjectLabel}={{0}}"));
        kinds.Add(new("image", ["images", "-q"], ["rmi"], $"label={ProjectLabelOfImages}={{0}}"));
        return kinds;
    }

    private async Task<IReadOnlyList<string>> ListAsync(Kind kind, string project, CancellationToken cancellationToken)
    {
        var filter = string.Format(CultureInfo.InvariantCulture, kind.Filter, kind.Name == "pod" ? Regex.Escape(project) : project);
        var ids = await EngineLinesAsync([.. kind.List, "--filter", filter], cancellationToken);
        return [.. ids.Distinct(StringComparer.Ordinal)];
    }

    private async Task<IReadOnlyList<Container>> InspectAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        // inspect has the same shape on Podman and Docker, unlike ps --format json.
        var result = await EngineAsync(".", ["container", "inspect", .. ids], options.EngineCommandTimeout, cancellationToken, check: false);
        if (string.IsNullOrWhiteSpace(result.Output))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(result.Output);
            return [.. document.RootElement.EnumerateArray().Select(Container.Read)];
        }
        catch (JsonException)
        {
            // A container removed between ps and inspect makes the engine print an error next to the list.
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> EngineLinesAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var result = await EngineAsync(".", arguments, options.EngineCommandTimeout, cancellationToken);
        return [.. result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private async Task<EngineResult> EngineAsync(
        string directory, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken, bool check = true,
        IReadOnlyDictionary<string, string>? extra = null)
    {
        var variables = FactorySecrets.Remove([]);
        foreach (var (name, value) in extra ?? new Dictionary<string, string>())
        {
            variables[name] = value;
        }

        foreach (var name in ComposeVariables)
        {
            variables[name] = null;
        }

        var output = new StringBuilder();
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.ContainerCommand, arguments, directory, null, timeout, variables),
            line =>
            {
                lock (output)
                {
                    output.AppendLine(line);
                }
            },
            cancellationToken);
        var result = new EngineResult(outcome, output.ToString());
        if (check && arguments[0] != "compose" && (outcome.ExitCode != 0 || outcome.TimedOut))
        {
            throw new EnvironmentException($"{options.ContainerCommand} {string.Join(' ', arguments.Take(3))} failed: {result.Text}");
        }

        return result;
    }

    private sealed record EngineResult(ProcessOutcome Outcome, string Output)
    {
        public string Text
        {
            get
            {
                var text = (Output + Outcome.Stderr).Trim();
                return Outcome.TimedOut ? text + "\n(timed out)" : text;
            }
        }
    }

    private sealed record Container(string ContainerId, string RunState, int Exit, string? HealthStatus, IReadOnlyDictionary<string, string> LabelValues, IReadOnlyDictionary<string, int> HostPorts)
    {
        public static Container Read(JsonElement element)
        {
            var state = element.GetProperty("State");
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (element.TryGetProperty("Config", out var config) && config.TryGetProperty("Labels", out var labelMap) && labelMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var label in labelMap.EnumerateObject())
                {
                    labels[label.Name] = label.Value.GetString() ?? "";
                }
            }

            // "5432/tcp": [{ "HostIp": "127.0.0.1", "HostPort": "43159" }]
            var ports = new Dictionary<string, int>(StringComparer.Ordinal);
            if (element.TryGetProperty("NetworkSettings", out var network) && network.TryGetProperty("Ports", out var portMap) && portMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var port in portMap.EnumerateObject())
                {
                    var bindings = port.Value.ValueKind == JsonValueKind.Array ? port.Value.EnumerateArray().ToList() : [];
                    if (bindings.Count > 0
                        && int.TryParse(bindings[0].GetProperty("HostPort").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var hostPort))
                    {
                        ports[port.Name] = hostPort;
                    }
                }
            }

            string? health = null;
            if (state.TryGetProperty("Health", out var healthState) && healthState.ValueKind == JsonValueKind.Object
                && healthState.TryGetProperty("Status", out var healthStatus) && healthStatus.GetString() is { Length: > 0 } value)
            {
                health = value;
            }

            return new Container(
                element.GetProperty("Id").GetString()!,
                state.GetProperty("Status").GetString() ?? "",
                state.TryGetProperty("ExitCode", out var exit) ? exit.GetInt32() : 0,
                health,
                labels,
                ports);
        }
    }

    [GeneratedRegex(@"\{(?<service>[A-Za-z0-9._-]+):(?<port>[0-9]{1,5})(/(?<protocol>tcp|udp))?\}")]
    private static partial Regex Placeholder();

    /// <summary>A project name, also at the start of its networks' and volumes' names (<c>&lt;project&gt;_default</c>).</summary>
    [GeneratedRegex(@"^(?<project>factory-[a-z0-9]{1,12}-(?<task>[0-9]{1,18})(-[a-z0-9-]+)?)(_.*)?$")]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex PurposePattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Test services of {Project} are ready ({Endpoints} ports)")]
    private partial void LogStarted(string project, int endpoints);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Test services of {Project} left {Leftovers} behind")]
    private partial void LogLeftovers(string project, string leftovers);
}
