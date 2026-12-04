using System.Text;
using Factory.Data;
using Factory.Domain.Profiles;
using Factory.Domain.Variables;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Verification;

/// <summary>One restore, build or test command and how it ended; <see cref="Output"/> keeps the end of what it printed.</summary>
public sealed record CommandRun(string Command, int? ExitCode, bool TimedOut, TimeSpan Duration, string Output)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

public enum PreparationStatus
{
    /// <summary>Restored, built, test services (if any) ready.</summary>
    Ready,

    /// <summary>Neither the profile nor the repository's stack names a build command.</summary>
    NotConfigured,

    RestoreFailed,

    /// <summary>The build failed: the task goes straight to a fix, no other gate runs (ADR-0011).</summary>
    BuildFailed,

    ServicesFailed,
}

/// <summary>
/// A worktree ready for the acceptance gates. <see cref="Variables"/> is the environment for the project's test
/// commands; <see cref="Secrets"/> are the values masked in what they print. Disposing stops the test services.
/// </summary>
public sealed class PreparedEnvironment(
    PreparationStatus status,
    IReadOnlyList<CommandRun> restore,
    IReadOnlyList<CommandRun> build,
    RunningServices? services,
    string? error,
    IReadOnlyDictionary<string, string?> variables,
    IReadOnlyList<string>? secrets = null,
    IReadOnlyList<string>? projectVariables = null) : IAsyncDisposable
{
    public PreparationStatus Status { get; } = status;

    public IReadOnlyList<CommandRun> Restore { get; } = restore;

    public IReadOnlyList<CommandRun> Build { get; } = build;

    public RunningServices? Services { get; } = services;

    /// <summary>Why preparation stopped, for the report and the fix; null when ready.</summary>
    public string? Error { get; } = error;

    public IReadOnlyDictionary<string, string?> Variables { get; } = variables;

    /// <summary>Secret values of the project's variables (T-045), masked in command output.</summary>
    public IReadOnlyList<string> Secrets { get; } = secrets ?? [];

    /// <summary>Names of the variables the project set in the factory (T-045).</summary>
    public IReadOnlyList<string> ProjectVariables { get; } = projectVariables ?? [];

    public ValueTask DisposeAsync() => Services?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Prepares a task's worktree for acceptance (ADR-0011, T-015): restore by the lock files, build, and the profile's
/// test services as the task's own compose project, started while the build runs. Commands run in the worktree
/// without the factory's secrets, with the project's own variables (T-045), and with what Testcontainers needs to work
/// on Podman (PoC-4).
/// </summary>
public sealed partial class AcceptanceEnvironment(
    VerificationOptions options, TestServices services, ILogger<AcceptanceEnvironment> logger, ProjectVariableRepository? projectVariables = null)
{
    private const int MaxOutputChars = 64_000;

    private readonly Lock _dockerHostLock = new();
    private Task<string?>? _dockerHost;

    public Task<PreparedEnvironment> PrepareAsync(TaskWorkspace workspace, EnvironmentSettings? settings, string composeProject, CancellationToken cancellationToken = default) =>
        PrepareAsync(workspace, settings, composeProject, null, cancellationToken);

    /// <summary>
    /// The same with the project's variables given (a baseline keys its cache by the very variables it ran with); null
    /// reads them now.
    /// </summary>
    public async Task<PreparedEnvironment> PrepareAsync(
        TaskWorkspace workspace, EnvironmentSettings? settings, string composeProject, IReadOnlyList<ProjectVariable>? variables,
        CancellationToken cancellationToken = default)
    {
        var project = variables ?? (projectVariables is null ? [] : await projectVariables.ValuesAsync(workspace.ProjectId, cancellationToken));
        var secrets = ProjectVariables.SecretValues(project);
        IReadOnlyList<string> names = [.. project.Select(v => v.Name)];
        BuildPlan plan;
        try
        {
            plan = BuildCommands.For(workspace.Path, settings?.Restore, settings?.Build);
        }
        catch (EnvironmentException e)
        {
            return new PreparedEnvironment(
                PreparationStatus.NotConfigured, [], [], null, e.Message, await VariablesAsync(null, project, cancellationToken), secrets, names);
        }

        var commandVariables = await VariablesAsync(null, project, cancellationToken);

        // Pulling images and starting containers takes about as long as a build (PoC-2): both at once.
        using var stopServices = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<RunningServices>? servicesTask = settings?.Services?.File is null
            ? null
            : services.StartAsync(workspace, settings.Services, composeProject, project.ToDictionary(v => v.Name, v => v.Value), stopServices.Token);

        RunningServices? running = null;
        var handedOver = false;
        try
        {
            var restore = new List<CommandRun>();
            var build = new List<CommandRun>();
            (PreparationStatus Status, string Error)? failure = null;

            foreach (var command in plan.Restore)
            {
                var run = await RunAsync(workspace, command, commandVariables, options.RestoreTimeout, secrets, cancellationToken);
                restore.Add(run);
                if (!run.Succeeded)
                {
                    failure = (PreparationStatus.RestoreFailed, $"Restore failed: {command}");
                    break;
                }
            }

            if (failure is null && plan.Build.Count == 0)
            {
                failure = (PreparationStatus.NotConfigured, "No build command: the repository's stack was not recognized; set environment.build in the profile.");
            }

            if (failure is null)
            {
                foreach (var command in plan.Build)
                {
                    var run = await RunAsync(workspace, command, commandVariables, options.BuildTimeout, secrets, cancellationToken);
                    build.Add(run);
                    if (!run.Succeeded)
                    {
                        failure = (PreparationStatus.BuildFailed, $"Build failed: {command}");
                        break;
                    }
                }
            }

            if (servicesTask is not null && failure is null)
            {
                try
                {
                    running = await servicesTask;
                }
                catch (EnvironmentException e)
                {
                    failure = (PreparationStatus.ServicesFailed, ProjectVariables.Mask(e.Message, secrets));
                }
            }

            if (failure is { } failed)
            {
                LogNotReady(workspace.TaskId, failed.Status, failed.Error);
                return new PreparedEnvironment(failed.Status, restore, build, null, failed.Error, commandVariables, secrets, names);
            }

            handedOver = true;
            return new PreparedEnvironment(
                PreparationStatus.Ready, restore, build, running, null, await VariablesAsync(running, project, cancellationToken), secrets, names);
        }
        finally
        {
            // Whatever ended preparation without handing the services over (a failed build, an exception,
            // cancellation): no gate will use them. A start still running is cancelled and cleans up after itself.
            if (!handedOver && servicesTask is not null)
            {
                if (!servicesTask.IsCompleted)
                {
                    await stopServices.CancelAsync();
                }

                try
                {
                    await (await servicesTask).DisposeAsync();
                }
                catch (Exception e) when (e is EnvironmentException or OperationCanceledException)
                {
                    // It failed or was cancelled: StartAsync removed what it had started.
                }
            }
        }
    }

    /// <summary>Runs a project command in the worktree through the shell, without the factory's secrets.</summary>
    public Task<CommandRun> RunAsync(
        TaskWorkspace workspace, string command, IReadOnlyDictionary<string, string?> variables, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(workspace, command, variables, timeout, null, cancellationToken);

    /// <summary>
    /// Runs a project command in the worktree through the shell, without the factory's secrets; <paramref name="secrets"/>
    /// are masked in what it printed.
    /// </summary>
    public async Task<CommandRun> RunAsync(
        TaskWorkspace workspace, string command, IReadOnlyDictionary<string, string?> variables, TimeSpan timeout, IReadOnlyCollection<string>? secrets,
        CancellationToken cancellationToken = default)
    {
        var output = new StringBuilder();
        var arguments = IsPowerShell
            // A failing native command stops the script, and the trap passes its own exit code on (not pwsh's 1).
            ? new[] { "-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference = 'Stop'; $PSNativeCommandUseErrorActionPreference = $true; trap {{ if ($_.Exception -is [System.Management.Automation.NativeCommandExitException]) {{ exit $_.Exception.ExitCode }}; exit 1 }}; {command}" }
            : ["-ec", command];
        // The factory's secrets go even when a caller passes its own variables.
        var environment = FactorySecrets.Remove(new Dictionary<string, string?>(variables));
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.Shell, arguments, workspace.Path, null, timeout, environment),
            // Masked line by line, before the output is cut to its end: a secret is never split by the cut.
            line => Append(output, ProjectVariables.Mask(line, secrets)),
            cancellationToken);
        // A cancelled run is not a failed build: the caller stops, it does not send the task to a fix.
        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome.Stderr.Length > 0)
        {
            Append(output, ProjectVariables.Mask(outcome.Stderr, secrets));
        }

        return new CommandRun(command, outcome.ExitCode, outcome.TimedOut, outcome.Duration, Tail(output));
    }

    /// <summary>
    /// The environment of the project's commands: the factory's secrets removed, the project's variables (T-045), the
    /// test services' variables, build servers that do not outlive the command, and Testcontainers pointed at Podman
    /// without Ryuk (PoC-4). The services' variables win over the project's: they point at the services of this run.
    /// </summary>
    public Task<IReadOnlyDictionary<string, string?>> VariablesAsync(RunningServices? running, CancellationToken cancellationToken = default) =>
        VariablesAsync(running, null, cancellationToken);

    /// <summary>The same, with the project's variables.</summary>
    public async Task<IReadOnlyDictionary<string, string?>> VariablesAsync(
        RunningServices? running, IReadOnlyList<ProjectVariable>? project, CancellationToken cancellationToken = default)
    {
        var variables = FactorySecrets.Remove([]);
        variables["CI"] = "true";
        variables["DOTNET_NOLOGO"] = "1";
        variables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        variables["MSBUILDDISABLENODEREUSE"] = "1";
        variables["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        if (await DockerHostAsync(cancellationToken) is { } dockerHost)
        {
            variables["DOCKER_HOST"] = dockerHost;
        }

        if (!Path.GetFileNameWithoutExtension(options.ContainerCommand).Equals("docker", StringComparison.OrdinalIgnoreCase))
        {
            variables["TESTCONTAINERS_RYUK_DISABLED"] = "true";
        }

        foreach (var variable in project ?? [])
        {
            variables[variable.Name] = variable.Value;
        }

        foreach (var (name, value) in running?.Variables ?? new Dictionary<string, string>())
        {
            variables[name] = value;
        }

        return variables;
    }

    private bool IsPowerShell => Path.GetFileNameWithoutExtension(options.Shell) is "pwsh" or "powershell";

    /// <summary>A value as one literal argument for the configured shell: single quotes, nothing inside expanded.</summary>
    public string Quote(string value) => IsPowerShell
        ? "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'"
        : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>The configured host, or Podman's API endpoint (asked once): the machine pipe on Windows, the socket elsewhere.</summary>
    private Task<string?> DockerHostAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.DockerHost))
        {
            return Task.FromResult<string?>(options.DockerHost);
        }

        if (Path.GetFileNameWithoutExtension(options.ContainerCommand).Equals("docker", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(null);
        }

        lock (_dockerHostLock)
        {
            // Not tied to the first caller's cancellation: the answer is shared.
            _dockerHost ??= AskPodmanAsync();
        }

        return _dockerHost.WaitAsync(cancellationToken);
    }

    private async Task<string?> AskPodmanAsync()
    {
        string[] query = OperatingSystem.IsWindows()
            ? ["machine", "inspect", "--format", "{{.ConnectionInfo.PodmanPipe.Path}}"]
            : ["info", "--format", "{{.Host.RemoteSocket.Path}}"];
        var path = new StringBuilder();
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.ContainerCommand, query, ".", null, options.EngineCommandTimeout),
            line => path.Append(line.Trim()),
            CancellationToken.None);
        var value = path.ToString();
        if (outcome.ExitCode == 0 && value.Length > 0)
        {
            return OperatingSystem.IsWindows() ? PipeUri(value) : "unix://" + value;
        }

        LogNoDockerHost(outcome.Stderr.Trim());
        return null;
    }

    /// <summary>
    /// The Docker endpoint of a Windows named pipe: <c>\\.\pipe\podman-machine-default</c> becomes
    /// <c>npipe://./pipe/podman-machine-default</c> (PoC-4); with the pipe's leading slashes kept the host is empty
    /// and Testcontainers refuses it ("The endpoint is not a npipe URI").
    /// </summary>
    public static string PipeUri(string pipePath) => "npipe://" + pipePath.Replace('\\', '/').TrimStart('/');

    private static void Append(StringBuilder output, string text)
    {
        lock (output)
        {
            output.AppendLine(text);

            // Keep the end: that is where builds and tests say what failed.
            if (output.Length > MaxOutputChars * 2)
            {
                output.Remove(0, output.Length - MaxOutputChars);
            }
        }
    }

    private static string Tail(StringBuilder output)
    {
        lock (output)
        {
            return output.Length > MaxOutputChars ? output.ToString(output.Length - MaxOutputChars, MaxOutputChars) : output.ToString();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Acceptance environment of task {TaskId} is not ready: {Status}, {Error}")]
    private partial void LogNotReady(long taskId, PreparationStatus status, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Podman did not tell its API endpoint; Testcontainers in project tests will use their default: {Error}")]
    private partial void LogNoDockerHost(string error);
}

/// <summary>Stops test services of tasks that ended while their acceptance was running (a worker died in the middle).</summary>
public sealed partial class ServicesJanitor(TestServices services, TaskRepository tasks, ProjectCheckRepository checks, ILogger<ServicesJanitor> logger) : BackgroundService
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var stopped = await services.RemoveEndedAsync(
                    async (ids, cancellationToken) => await tasks.GetStatusesAsync(ids, cancellationToken),
                    checks.RunningAsync, stoppingToken);
                foreach (var project in stopped)
                {
                    LogStopped(project);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogSweepFailed(e);
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped the test services {Project} of an ended task")]
    private partial void LogStopped(string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Test services cleanup failed; will retry")]
    private partial void LogSweepFailed(Exception exception);
}

public static class VerificationServiceCollectionExtensions
{
    /// <summary>The acceptance environment and the cleanup of leftover test services; needs Factory DB registered.</summary>
    public static IServiceCollection AddFactoryVerification(this IServiceCollection services, Func<IServiceProvider, VerificationOptions> options)
    {
        services.AddSingleton(options);
        services.TryAddSingleton<TaskRepository>();
        services.TryAddSingleton<ProjectCheckRepository>();
        services.AddSingleton<TestServices>();
        services.AddSingleton<AcceptanceEnvironment>();
        services.AddSingleton<Gates.AcceptanceGates>();
        services.AddSingleton<Gates.ISecurityScanners, Gates.SecurityScanners>();
        services.AddSingleton<Gates.DotnetSca>();
        services.AddSingleton<Gates.Baselines>();
        services.AddHostedService<ServicesJanitor>();
        return services;
    }
}
