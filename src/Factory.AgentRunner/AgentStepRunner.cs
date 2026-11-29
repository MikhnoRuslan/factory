using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Json.Schema;

namespace Factory.AgentRunner;

/// <summary>Everything a step contract needs to build the agent's task (T-008).</summary>
public sealed record StepContext(ClaimedStep Claim, FactoryTask Task, Project Project, FactoryProfile Profile, TaskWorkspace Workspace);

/// <summary>The agent's task for one step: the prompt (through stdin) and the JSON Schema of its answer, without <c>$schema</c>.</summary>
public sealed record StepInvocation(string Prompt, string SchemaJson);

/// <summary>
/// What each step gives the agent and how its answer turns into a verdict (ADR-0007, T-008): context package,
/// prompt, result schema.
/// </summary>
public interface IStepContracts
{
    Task<StepInvocation> BuildAsync(StepContext context, CancellationToken cancellationToken);

    StepVerdict ReadVerdict(StepContext context, JsonElement result);
}

public enum StepRunResult
{
    /// <summary>The verdict was recorded and the task moved on.</summary>
    Completed,

    /// <summary>The step failed technically and went back to the queue (or failed the task after its last attempt).</summary>
    Failed,

    /// <summary>The worker lost the step (lease taken, task cancelled); nothing was recorded.</summary>
    Lost,
}

public sealed record AgentRunnerOptions
{
    /// <summary>Raw CLI streams go to <c>logs/&lt;task&gt;/</c> under it; paths in the database are relative to it.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Lease of a claimed step; heartbeats go three times per lease.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Step timeout when the profile sets none.</summary>
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// Runs one claimed agent step (ADR-0004, ADR-0007): prepares the worktree, builds the task from the step contract,
/// runs the CLI with heartbeats and a live log, records tokens and limits, validates the answer against the schema
/// (one rerun when it does not match, not counted as a round), commits the work of steps that change code, and
/// completes or fails the step.
/// </summary>
public sealed class AgentStepRunner(
    IEnumerable<IAgentBackend> backends,
    IStepContracts contracts,
    StepWorkspaces workspaces,
    StepBroker broker,
    TaskRepository tasks,
    ProjectRepository projects,
    ProfileRepository profiles,
    AgentRunRepository runs,
    WorkspaceManager git,
    AgentRunnerOptions options)
{
    private readonly Dictionary<Executor, IAgentBackend> _backends = backends.ToDictionary(b => b.Executor);

    public IReadOnlyCollection<Executor> Executors => _backends.Keys;

    public async Task<StepRunResult> RunAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken)
    {
        await using var prepared = await workspaces.PrepareAsync(claim, worker, cancellationToken);
        if (prepared is null)
        {
            return StepRunResult.Lost;
        }

        var task = await tasks.GetAsync(claim.TaskId, cancellationToken) ?? throw new InvalidOperationException($"Task {claim.TaskId} is gone.");
        var project = await projects.GetAsync(task.ProjectId, cancellationToken) ?? throw new InvalidOperationException($"Project {task.ProjectId} is gone.");
        var profile = await LoadProfileAsync(task.ProjectId, claim.ProfileVersion, cancellationToken);
        var spec = StepCatalog.Describe(profile, claim.Step);
        if (!_backends.TryGetValue(spec.Executor, out var backend) || spec.Model is null)
        {
            return await FailAsync(claim, worker, $"no agent backend for {spec.Executor} with model '{spec.Model}'", cancellationToken);
        }

        var context = new StepContext(claim, task, project, profile, prepared.Workspace);
        var invocation = await contracts.BuildAsync(context, cancellationToken);
        var access = WritesCode(claim.Step, profile) ? AgentAccess.Write : AgentAccess.ReadOnly;
        var rules = Path.Combine(prepared.Workspace.Path, "AGENTS.md");
        var request = new AgentRequest(
            prepared.Workspace.Path, invocation.Prompt, spec.Model, spec.Effort is { } effort ? DbValues.Effort.ToDb(effort) : null,
            invocation.SchemaJson, access, File.Exists(rules) ? rules : null, Timeout(claim.Step, profile), RawLogPath(claim, ""));

        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = HeartbeatAsync(claim, worker, lost);
        try
        {
            var (result, output) = await RunAgentAsync(backend, claim, request, invocation, lost.Token);
            if (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return StepRunResult.Lost;
            }

            if (result.Outcome != RunOutcome.Succeeded)
            {
                return await FailAsync(claim, worker, $"{backend.Executor} {result.Outcome}: {result.Error}", cancellationToken);
            }

            if (output is null)
            {
                return await FailAsync(claim, worker, $"the answer did not match the result schema twice: {result.Error}", cancellationToken);
            }

            var verdict = contracts.ReadVerdict(context, output.Value);
            var stored = JsonNode.Parse(output.Value.GetRawText())!.AsObject();
            if (access == AgentAccess.Write)
            {
                stored["commit"] = await git.CommitAsync(prepared.Workspace, CommitMessage(claim, task, spec), lost.Token);
            }

            return await broker.CompleteAsync(claim, worker, verdict, stored.ToJsonString(), cancellationToken)
                ? StepRunResult.Completed
                : StepRunResult.Lost;
        }
        finally
        {
            await lost.CancelAsync();
            await heartbeat;
        }
    }

    /// <summary>
    /// Runs the agent, and once more when its answer does not match the schema: a format slip is the agent's, not a
    /// failed round (T-007). Returns the last result and the valid answer, or null when both answers were invalid.
    /// </summary>
    private async Task<(AgentResult Result, JsonElement? Output)> RunAgentAsync(
        IAgentBackend backend, ClaimedStep claim, AgentRequest request, StepInvocation invocation, CancellationToken cancellationToken)
    {
        var schema = JsonSchema.FromText(invocation.SchemaJson);
        var result = await RunOnceAsync(backend, claim, request, cancellationToken);
        if (result.Outcome != RunOutcome.Succeeded)
        {
            return (result, null);
        }

        var error = Validate(schema, result.StructuredOutput);
        if (error is null)
        {
            return (result, result.StructuredOutput);
        }

        var rerun = request with
        {
            Prompt = request.Prompt + "\n\nYour previous answer did not match the required JSON schema (" + error
                + "). Do the task again and answer strictly in the schema.",
            RawLogPath = RawLogPath(claim, "-rerun"),
        };
        result = await RunOnceAsync(backend, claim, rerun, cancellationToken);
        if (result.Outcome != RunOutcome.Succeeded)
        {
            return (result, null);
        }

        error = Validate(schema, result.StructuredOutput);
        return error is null ? (result, result.StructuredOutput) : (result with { Error = error }, null);
    }

    private async Task<AgentResult> RunOnceAsync(IAgentBackend backend, ClaimedStep claim, AgentRequest request, CancellationToken cancellationToken)
    {
        var lines = Channel.CreateUnbounded<AgentLogLine>(new UnboundedChannelOptions { SingleReader = true });
        var writer = WriteLogsAsync(claim, lines.Reader);
        AgentResult result;
        try
        {
            result = await backend.RunAsync(request, e => lines.Writer.TryWrite(ToLogLine(e)), cancellationToken);
        }
        finally
        {
            lines.Writer.TryComplete();
            await writer;
        }

        var provider = backend.Executor == Executor.Codex ? "codex" : "claude";
        if (result.Usage.Total > 0)
        {
            await runs.AddTokenUsageAsync(claim.TaskId, claim.ExecutionId, new TokenUsageRecord(
                provider, result.Model ?? request.Model, result.Usage.Input, result.Usage.CacheRead, result.Usage.CacheWrite,
                result.Usage.Output, result.EquivalentCostUsd), CancellationToken.None);
        }

        foreach (var window in result.RateLimit?.Windows ?? [])
        {
            await runs.AddRateLimitAsync(
                new RateLimitReading(provider, window.Window, (decimal)window.Utilization * 100, LimitStatus(window.Status), window.ResetsAt),
                CancellationToken.None);
        }

        await runs.SetExecutionDetailsAsync(
            claim.ExecutionId, null, result.SessionId, Path.GetRelativePath(options.DataDirectory, request.RawLogPath), result.ExitCode, CancellationToken.None);
        return result;
    }

    /// <summary>
    /// Writes log lines in small batches while the agent runs, so the UI sees them live. The condensed log is a view:
    /// a batch the database refuses after a few tries is dropped (the raw stream file has everything), and the agent
    /// and the step go on.
    /// </summary>
    private async Task WriteLogsAsync(ClaimedStep claim, ChannelReader<AgentLogLine> reader)
    {
        var batch = new List<AgentLogLine>();
        while (await reader.WaitToReadAsync())
        {
            while (batch.Count < 100 && reader.TryRead(out var line))
            {
                // PostgreSQL text cannot hold NUL.
                batch.Add(line with { Text = line.Text.Replace('\0', ' ') });
            }

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await runs.AddLogsAsync(claim.TaskId, claim.StepRunId, claim.ExecutionId, batch, CancellationToken.None);
                    break;
                }
                catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException && attempt < 3)
                {
                    await Task.Delay(500 * attempt);
                }
                catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException)
                {
                    break;
                }
            }

            batch.Clear();
            await Task.Delay(200);
        }
    }

    /// <summary>
    /// Keeps the lease while the agent works. When the lease is lost (taken over, task cancelled), or cannot be
    /// confirmed before it would run out (the database is unreachable), the run is cancelled: another worker may take
    /// the step, and two agents must never work in one worktree.
    /// </summary>
    private async Task HeartbeatAsync(ClaimedStep claim, string worker, CancellationTokenSource lost)
    {
        var confirmed = DateTimeOffset.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(options.Lease / 3, lost.Token);
                try
                {
                    if (!await broker.HeartbeatAsync(claim, worker, lost.Token))
                    {
                        await lost.CancelAsync();
                        return;
                    }

                    confirmed = DateTimeOffset.UtcNow;
                }
                catch (Exception e) when (e is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
                {
                    if (DateTimeOffset.UtcNow - confirmed > options.Lease * 2 / 3)
                    {
                        await lost.CancelAsync();
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<StepRunResult> FailAsync(ClaimedStep claim, string worker, string error, CancellationToken cancellationToken) =>
        await broker.FailAsync(claim, worker, error, cancellationToken) ? StepRunResult.Failed : StepRunResult.Lost;

    private async Task<FactoryProfile> LoadProfileAsync(long projectId, int version, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetVersionAsync(projectId, version, cancellationToken)
            ?? throw new InvalidOperationException($"Project {projectId} has no profile version {version}.");
        return ProfileLoader.FromJson(stored.ProfileJson).Profile
            ?? throw new InvalidOperationException($"Stored profile {version} of project {projectId} is invalid.");
    }

    /// <summary>Implement, Write tests and agent custom steps change code; the others only read it.</summary>
    public static bool WritesCode(StepRef step, FactoryProfile profile) => step.Kind switch
    {
        StepKind.Implement or StepKind.WriteTests => true,
        StepKind.Custom => profile.CustomSteps.Any(c => c.Name == step.CustomId && c.Kind == CustomStepKind.Agent),
        _ => false,
    };

    private TimeSpan Timeout(StepRef step, FactoryProfile profile)
    {
        var steps = profile.Steps;
        StepSettings? settings = step.Kind switch
        {
            StepKind.Refinement => steps.Refinement,
            StepKind.Planning => steps.Planning,
            StepKind.Implement => steps.Implement,
            StepKind.WriteTests => steps.WriteTests,
            StepKind.Critic => steps.Critic,
            StepKind.Judge => steps.Judge,
            _ => null,
        };
        var custom = step.IsCustom ? profile.CustomSteps.FirstOrDefault(c => c.Name == step.CustomId)?.Timeout : null;
        var configured = settings?.TimeoutSpan ?? (custom is null ? null : new StepSettings { Timeout = custom }.TimeoutSpan);
        return configured ?? options.DefaultTimeout;
    }

    private string RawLogPath(ClaimedStep claim, string suffix) => Path.Combine(
        options.DataDirectory, "logs", claim.TaskId.ToString(CultureInfo.InvariantCulture),
        string.Create(CultureInfo.InvariantCulture, $"{claim.StepRunId}-{claim.Attempt}{suffix}.jsonl.gz"));

    private static string CommitMessage(ClaimedStep claim, FactoryTask task, StepSpec spec)
    {
        var round = claim.Round is { } r ? string.Create(CultureInfo.InvariantCulture, $", round {r}") : "";
        var fix = claim.Fix is { } f ? string.Create(CultureInfo.InvariantCulture, $", fix {f}") : "";
        return string.Create(CultureInfo.InvariantCulture, $"factory: {spec.Name}{round}{fix}\n\nTask {task.Id}: {task.Title}");
    }

    private static string? Validate(JsonSchema schema, JsonElement? output)
    {
        if (output is null)
        {
            return "no structured answer";
        }

        var evaluation = schema.Evaluate(output.Value, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (evaluation.IsValid)
        {
            return null;
        }

        var errors = evaluation.Details?
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"))
            .Take(5)
            .ToList() ?? [];
        return errors.Count > 0 ? string.Join("; ", errors) : "schema validation failed";
    }

    private static AgentLogLine ToLogLine(AgentEvent e) => new(e.At, e.Kind switch
    {
        AgentEventKind.Tool => AgentLogKind.Tool,
        AgentEventKind.Result => AgentLogKind.Result,
        AgentEventKind.Error => AgentLogKind.Error,
        _ => AgentLogKind.Message,
    }, e.Text);

    /// <summary>Claude reports allowed, allowed_warning or rejected.</summary>
    private static string LimitStatus(string status) => status switch
    {
        "rejected" or "blocked" => "blocked",
        _ when status.Contains("warning", StringComparison.OrdinalIgnoreCase) => "near_limit",
        _ => "allowed",
    };
}
