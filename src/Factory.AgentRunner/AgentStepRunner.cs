using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Factory.AgentRunner.Agents;
using Factory.AgentRunner.Memory;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Limits;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Risk;
using Factory.Domain.Variables;
using Factory.Workspace;
using Json.Schema;
using Npgsql;

namespace Factory.AgentRunner;

/// <summary>Everything a step contract needs to build the agent's task (T-008).</summary>
/// <param name="Files">
/// The project's stored files when it reads them from the factory (T-036); null when they come from the worktree.
/// </param>
/// <param name="Variables">The project's environment variables (T-045); the prompt names them, the session gets those open to agents.</param>
public sealed record StepContext(
    ClaimedStep Claim, FactoryTask Task, Project Project, FactoryProfile Profile, TaskWorkspace Workspace, StoredFiles? Files = null,
    IReadOnlyList<ProjectVariable>? Variables = null)
{
    /// <summary>The variables the agent's session gets: those open to agents.</summary>
    public IReadOnlyDictionary<string, string> AgentVariables =>
        (Variables ?? []).Where(v => v.ForAgents).ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    /// <summary>Secret values the session was given, masked in its logs.</summary>
    public IReadOnlyList<string> AgentSecrets => ProjectVariables.SecretValues((Variables ?? []).Where(v => v.ForAgents));
}

/// <summary>The version of a project's stored files a step works with.</summary>
public sealed record StoredFiles(int Version, ProjectFileTree Tree);

/// <summary>The agent's task for one step: the prompt (through stdin) and the JSON Schema of its answer, without <c>$schema</c>.</summary>
/// <param name="Skills">The step's skills, loaded natively for its session: the factory's own, then the project's.</param>
public sealed record StepInvocation(string Prompt, string SchemaJson, IReadOnlyList<SkillPackage>? Skills = null);

/// <summary>
/// What each step gives the agent and how its answer turns into a verdict (ADR-0007, T-008): context package,
/// prompt, result schema.
/// </summary>
public interface IStepContracts
{
    Task<StepInvocation> BuildAsync(StepContext context, CancellationToken cancellationToken);

    /// <summary>The synthesis of a Planning step with two plans (T-034): the step's context plus the plans to merge.</summary>
    Task<StepInvocation> BuildSynthesisAsync(StepContext context, IReadOnlyList<PlanDraft> drafts, CancellationToken cancellationToken);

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

    /// <summary>
    /// The agent ran into its subscription limit: the step went back to the queue without using up an attempt and
    /// waits for the window to reset (T-028).
    /// </summary>
    WaitingForLimit,
}

public sealed record AgentRunnerOptions
{
    /// <summary>Raw CLI streams go to <c>logs/&lt;task&gt;/</c> under it; paths in the database are relative to it.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Lease of a claimed step; heartbeats go three times per lease.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Step timeout when the profile sets none.</summary>
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A CLI session that writes nothing for this long is killed as hung (T-037), instead of holding its slot until the
    /// step's timeout (<c>Factory:AgentRunner:IdleTimeout</c>).
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a provider that answered overloaded or unavailable (503, 529) gets no new steps (T-037).</summary>
    public TimeSpan UnavailableWait { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a limit the CLI told without a reset time holds the provider (T-037): the reading gets this reset, so a
    /// newer limit is never hidden behind an older reading of the same window that had one.
    /// </summary>
    public TimeSpan LimitWait { get; init; } = TimeSpan.FromHours(1);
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
    AgentRunnerOptions options,
    StepMemory? memory = null,
    ProjectFilesRepository? projectFiles = null,
    ProjectVariableRepository? projectVariables = null)
{
    private readonly Dictionary<Executor, IAgentBackend> _backends = backends.ToDictionary(b => b.Executor);

    public IReadOnlyCollection<Executor> Executors => _backends.Keys;

    public async Task<StepRunResult> RunAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken)
    {
        // The lease is kept from the claim on: preparing the worktree can wait for a busy repository.
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = StepLease.KeepAsync(broker, claim, worker, options.Lease, lost);
        try
        {
            await using var prepared = await workspaces.PrepareAsync(claim, worker, lost.Token);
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

            var variables = projectVariables is null ? [] : await projectVariables.ValuesAsync(task.ProjectId, cancellationToken);
            var context = new StepContext(
                claim, task, project, profile, prepared.Workspace, await StoredFilesAsync(claim, task.ProjectId, cancellationToken), variables);
            var invocation = await contracts.BuildAsync(context, cancellationToken);
            await WarnOfLargeContextAsync(claim, prepared.Workspace, invocation, spec.Model, cancellationToken);
            if (claim.Step == StepRef.Planning && profile.Steps.Planning.HasSecondPlan)
            {
                return await RunPlanningAsync(context, invocation, worker, lost, cancellationToken);
            }

            // A high-risk change gets two independent reviewers on different models (T-041).
            if (claim.Step == StepRef.Critic && task.RiskLevel == RiskLevel.High && profile.Steps.Critic.HasSecondReviewer)
            {
                return await RunReviewPairAsync(context, invocation, backend, spec, worker, lost, cancellationToken);
            }

            var access = WritesCode(claim.Step, profile) ? AgentAccess.Write : AgentAccess.ReadOnly;
            var rules = AgentRules.Prepare(context);
            var request = new AgentRequest(
                prepared.Workspace.Path, invocation.Prompt, spec.Model, spec.Effort is { } effort ? DbValues.Effort.ToDb(effort) : null,
                invocation.SchemaJson, access, rules, Timeout(claim.Step, profile), RawLogPath(claim, ""), invocation.Skills,
                RulesOutsideRepo: context.Files is not null, Variables: context.AgentVariables, Secrets: context.AgentSecrets,
                IdleTimeout: options.IdleTimeout);

            var (result, output) = await RunAgentAsync(backend, claim, request, invocation, lost.Token);
            if (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return StepRunResult.Lost;
            }

            if (result.Outcome != RunOutcome.Succeeded)
            {
                return HitLimit(result)
                    ? await DeferAsync(claim, worker, LimitReason(backend.Executor.ToString(), result), cancellationToken)
                    : await FailAsync(claim, worker, $"{backend.Executor} {result.Outcome}: {result.Error}", cancellationToken);
            }

            if (output is null)
            {
                return await FailAsync(claim, worker, $"the answer did not match the result schema twice: {result.Error}", cancellationToken);
            }

            var verdict = contracts.ReadVerdict(context, output.Value);
            var stored = JsonNode.Parse(output.Value.GetRawText())!.AsObject();
            if (claim.Step == StepRef.SecurityReview)
            {
                Steps.StepContracts.MarkBlocking(context, stored);
            }
            Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? risk = null;
            if (access == AgentAccess.Write)
            {
                stored["commit"] = await git.CommitAsync(prepared.Workspace, CommitMessage(claim, task, spec), lost.Token);
                risk = await AssessRiskAsync(claim, prepared.Workspace, profile, lost.Token);
            }

            // A finding the security review leaves to a person makes the change high risk: a human merges it (T-037, T-041).
            if (claim.Step == StepRef.SecurityReview && Steps.StepContracts.DecisionReasons(stored) is { Count: > 0 } decisions)
            {
                risk = (connection, transaction, ct) => TaskRepository.SaveRiskAsync(
                    connection, transaction, claim.TaskId, claim.StepRunId, earlier => RiskAssessment.WithReasons(earlier, decisions), ct);
            }

            // Without Publish PR the task ends with its branch on the remote (branch_ready): the security review is
            // the last check of the change, so it pushes once the change passed.
            if (claim.Step == StepRef.SecurityReview && verdict == StepVerdict.Pass && !profile.Steps.Publish.Enabled)
            {
                await workspaces.PushAsync(prepared.Workspace, lost.Token);
            }

            var learnings = memory is null || context.Project.EvalRunId is not null ? null : await memory.ReadAsync(context, output.Value, lost.Token);
            return await broker.CompleteAsync(claim, worker, verdict, stored.ToJsonString(), Both(Save(claim, learnings), risk), cancellationToken)
                ? StepRunResult.Completed
                : StepRunResult.Lost;
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return StepRunResult.Lost;
        }
        finally
        {
            await lost.CancelAsync();
            await heartbeat;
        }
    }

    /// <summary>
    /// Assesses the risk of the task's change after a step that wrote code (T-041): by code from the diff against the
    /// base commit, saved with the step's completion so the route that follows sees it.
    /// </summary>
    private async Task<Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>> AssessRiskAsync(
        ClaimedStep claim, TaskWorkspace workspace, FactoryProfile profile, CancellationToken cancellationToken)
    {
        var files = await git.ChangedFileStatsAsync(workspace, workspace.BaseCommit, cancellationToken: cancellationToken);
        var assessment = RiskClassifier.Assess(files, RiskSettings.Of(profile));
        return (connection, transaction, ct) => TaskRepository.SaveRiskAsync(
            connection, transaction, claim.TaskId, claim.StepRunId, earlier => RiskAssessment.Combine(earlier, assessment), ct);
    }

    private static Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? Both(
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? first, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? second) =>
        first is null ? second
        : second is null ? first
        : async (connection, transaction, ct) =>
        {
            await first(connection, transaction, ct);
            await second(connection, transaction, ct);
        };

    /// <summary>The share of the model's window above which a context package is reported in the step's log (T-041).</summary>
    private const double LargeContextShare = 0.5;

    /// <summary>
    /// Writes a warning into the step's log when the context package (the prompt and the run folder: context, memory,
    /// project files) takes more than half of the model's window, at about four characters a token.
    /// </summary>
    private async Task WarnOfLargeContextAsync(ClaimedStep claim, TaskWorkspace workspace, StepInvocation invocation, string? model, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(workspace.Path, WorkspaceManager.RunFolder);
        var bytes = (long)invocation.Prompt.Length + (Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(f => new FileInfo(f).Length)
            : 0);
        var tokens = bytes / 4;
        var window = ContextWindowTokens(model);
        if (tokens <= window * LargeContextShare)
        {
            return;
        }

        var text = string.Create(CultureInfo.InvariantCulture,
            $"warning: the context package is about {tokens:N0} tokens, more than half of the model's window ({window:N0}); the agent may not read all of it");
        try
        {
            await runs.AddLogsAsync(claim.TaskId, claim.StepRunId, claim.ExecutionId, [new AgentLogLine(DateTimeOffset.UtcNow, AgentLogKind.Error, text)], cancellationToken);
        }
        catch (NpgsqlException)
        {
            // The warning is for people; a log the database refuses does not stop the step.
        }
    }

    /// <summary>The context window of a model in tokens: a million for a <c>[1m]</c> model, else the common 200k.</summary>
    internal static long ContextWindowTokens(string? model) =>
        model is not null && model.EndsWith("[1m]", StringComparison.OrdinalIgnoreCase) ? 1_000_000 : 200_000;

    private const string SecondReviewerLabel = "reviewer 2";

    /// <summary>
    /// The critic of a high-risk change (T-041): the step's model and the second reviewer's review the same round
    /// independently; their answers merge into one review, which rejects when either has a blocking remark. Two
    /// sessions of one CLI take turns (they share its skill folders in the worktree), different CLIs run side by side.
    /// A reviewer that fails fails the step: both run again on the retry.
    /// </summary>
    private async Task<StepRunResult> RunReviewPairAsync(
        StepContext context, StepInvocation invocation, IAgentBackend first, StepSpec spec, string worker, CancellationTokenSource lost,
        CancellationToken cancellationToken)
    {
        var claim = context.Claim;
        var second = context.Profile.Steps.Critic.SecondReviewer!;
        if (!_backends.TryGetValue(StepCatalog.ForModel(second.Model), out var secondBackend))
        {
            return await FailAsync(claim, worker, $"no agent backend for the second reviewer's model '{second.Model}'", cancellationToken);
        }

        var rules = AgentRules.Prepare(context);
        var timeout = Timeout(claim.Step, context.Profile);
        AgentRequest Request(string model, Effort? effort, string prompt, string suffix) => new(
            context.Workspace.Path, prompt, model, effort is { } e ? DbValues.Effort.ToDb(e) : null, invocation.SchemaJson, AgentAccess.ReadOnly,
            rules, timeout, RawLogPath(claim, suffix), invocation.Skills, RulesOutsideRepo: context.Files is not null,
            Variables: context.AgentVariables, Secrets: context.AgentSecrets, IdleTimeout: options.IdleTimeout);

        var firstRequest = Request(spec.Model!, spec.Effort, invocation.Prompt, "");
        var secondInvocation = invocation with { Prompt = invocation.Prompt + Steps.StepContracts.SecondReviewerNote };
        var secondRequest = Request(second.Model!, second.Effort, secondInvocation.Prompt, "-reviewer2");
        (AgentResult Result, JsonElement? Output) a, b;
        if (first.Executor == secondBackend.Executor)
        {
            a = await RunAgentAsync(first, claim, firstRequest, invocation, lost.Token);
            b = await RunAgentAsync(secondBackend, claim, secondRequest, secondInvocation, lost.Token, SecondReviewerLabel);
        }
        else
        {
            var both = await Task.WhenAll(
                RunAgentAsync(first, claim, firstRequest, invocation, lost.Token),
                RunAgentAsync(secondBackend, claim, secondRequest, secondInvocation, lost.Token, SecondReviewerLabel));
            (a, b) = (both[0], both[1]);
        }

        if (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return StepRunResult.Lost;
        }

        foreach (var (result, who) in new[] { (a.Result, spec.Model!), (b.Result, second.Model!) })
        {
            if (result.Outcome != RunOutcome.Succeeded && HitLimit(result))
            {
                return await DeferAsync(claim, worker, LimitReason(who, result), cancellationToken);
            }
        }

        if (a.Output is not { } firstAnswer || b.Output is not { } secondAnswer)
        {
            var (failed, model) = a.Output is null ? (a.Result, spec.Model) : (b.Result, second.Model);
            return await FailAsync(claim, worker, $"reviewer {model} {failed.Outcome}: {failed.Error}", cancellationToken);
        }

        var merged = Steps.StepContracts.MergeReviews(firstAnswer, spec.Model!, secondAnswer, second.Model!);
        using var document = JsonDocument.Parse(merged.ToJsonString());
        var verdict = contracts.ReadVerdict(context, document.RootElement);
        var learnings = memory is null || context.Project.EvalRunId is not null ? null : await memory.ReadAsync(context, document.RootElement, lost.Token);
        return await broker.CompleteAsync(claim, worker, verdict, merged.ToJsonString(), Save(claim, learnings), cancellationToken)
            ? StepRunResult.Completed
            : StepRunResult.Lost;
    }

    /// <summary>
    /// Runs the agent, and once more when its answer does not match the schema: a format slip is the agent's, not a
    /// failed round (T-007). Returns the last result and the valid answer, or null when both answers were invalid.
    /// </summary>
    private async Task<(AgentResult Result, JsonElement? Output)> RunAgentAsync(
        IAgentBackend backend, ClaimedStep claim, AgentRequest request, StepInvocation invocation, CancellationToken cancellationToken, string? label = null)
    {
        var schema = JsonSchema.FromText(invocation.SchemaJson);
        var result = await RunOnceAsync(backend, claim, request, cancellationToken, label);
        if (result.Outcome != RunOutcome.Succeeded && result.ErrorKind == ProviderErrorKind.Truncated)
        {
            // The answer was cut off at the output length limit: one more run, asked to be brief, is not a new attempt (T-037).
            result = await RunOnceAsync(backend, claim, request with
            {
                Prompt = request.Prompt + "\n\nYour previous answer was cut off at the output length limit. Do the task again and keep the answer "
                    + "short: summaries and notes in a few sentences, no code in the answer (the changes are in the files).",
                RawLogPath = request.RawLogPath.Replace(".jsonl.gz", "-shorter.jsonl.gz", StringComparison.Ordinal),
            }, cancellationToken, label);
        }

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
            RawLogPath = request.RawLogPath.Replace(".jsonl.gz", "-rerun.jsonl.gz", StringComparison.Ordinal),
        };
        result = await RunOnceAsync(backend, claim, rerun, cancellationToken, label);
        if (result.Outcome != RunOutcome.Succeeded)
        {
            return (result, null);
        }

        error = Validate(schema, result.StructuredOutput);
        return error is null ? (result, result.StructuredOutput) : (result with { Error = error }, null);
    }

    private async Task<AgentResult> RunOnceAsync(
        IAgentBackend backend, ClaimedStep claim, AgentRequest request, CancellationToken cancellationToken, string? label = null)
    {
        var lines = Channel.CreateUnbounded<AgentLogLine>(new UnboundedChannelOptions { SingleReader = true });
        var writer = WriteLogsAsync(claim, lines.Reader);
        AgentResult result;
        try
        {
            // Sessions that run side by side in one step say whose line it is.
            result = await backend.RunAsync(request, e => lines.Writer.TryWrite(label is null ? ToLogLine(e) : ToLogLine(e) with { Text = $"[{label}] {e.Text}" }), cancellationToken);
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
            // A reading is for the limits view: one the database refuses must not fail the step (T-034 met a new window).
            try
            {
                await runs.AddRateLimitAsync(
                    new RateLimitReading(provider, WindowName(window.Window), (decimal)window.Utilization * 100, DbValues.LimitStatus.ToDb(ReadStatus(window.Status)), window.ResetsAt),
                    CancellationToken.None);
            }
            catch (Npgsql.PostgresException)
            {
            }
        }

        // A limit or an outage the CLI told only in its error (Codex reports no windows): recorded as a window of its own,
        // so the worker holds the provider's new steps until it resets, or for a short while after an outage (T-037).
        if (result.Outcome != RunOutcome.Succeeded && ProviderErrors.IsRepeatable(result.ErrorKind) && !ReportedBlocked(result))
        {
            var now = DateTimeOffset.UtcNow;
            var (window, resets) = result.ErrorKind == ProviderErrorKind.Limit
                ? (ProviderErrors.LimitWindow, ProviderErrors.ResetsAt(result.Error, now) ?? now + options.LimitWait)
                : (ProviderErrors.UnavailableWindow, now + options.UnavailableWait);
            try
            {
                await runs.AddRateLimitAsync(new RateLimitReading(provider, window, 100m, DbValues.LimitStatus.ToDb(LimitStatus.Blocked), resets), CancellationToken.None);
            }
            catch (Npgsql.PostgresException)
            {
            }
        }

        // A plan of a two-plan Planning keeps its session with the plan; the execution row describes the synthesis.
        if (label is null || label == SynthesisLabel)
        {
            await runs.SetExecutionDetailsAsync(
                claim.ExecutionId, null, result.SessionId, RelativeLogPath(request), result.ExitCode, CancellationToken.None);
        }

        return result;
    }

    private const string SynthesisLabel = "synthesis";

    private string RelativeLogPath(AgentRequest request) => Path.GetRelativePath(options.DataDirectory, request.RawLogPath);

    /// <summary>The window as the CLI names it (<c>five_hour</c>, <c>seven_day</c>, per-model weekly ones), in the stored form.</summary>
    internal static string WindowName(string window)
    {
        var name = new string([.. window.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
        return name.Length > 40 ? name[..40] : name.Length == 0 ? "unknown" : name;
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
    /// Planning with two plans (ADR-0005, T-034): the step's model and the second plan's model write their plans at
    /// the same time, each kept as soon as it is valid; the synthesis merges them into the step's result. A retry
    /// reruns only what is missing. When one plan keeps failing, the last attempt merges the plan there is.
    /// </summary>
    private async Task<StepRunResult> RunPlanningAsync(
        StepContext context, StepInvocation invocation, string worker, CancellationTokenSource lost, CancellationToken cancellationToken)
    {
        var claim = context.Claim;
        var settings = context.Profile.Steps.Planning;
        var timeout = Timeout(claim.Step, context.Profile);
        var rules = AgentRules.Prepare(context);
        AgentRequest Request(string model, Effort? effort, StepInvocation from, string suffix) => new(
            context.Workspace.Path, from.Prompt, model, effort is { } e ? DbValues.Effort.ToDb(e) : null, from.SchemaJson, AgentAccess.ReadOnly,
            rules, timeout, RawLogPath(claim, suffix), from.Skills, RulesOutsideRepo: context.Files is not null, IdleTimeout: options.IdleTimeout);


        (PlanAuthor Author, string Model, Effort? Effort)[] authors =
        [
            (PlanAuthor.First, settings.Model!, settings.Effort),
            (PlanAuthor.Second, settings.SecondPlan!.Model!, settings.SecondPlan.Effort),
        ];
        var kept = await runs.ListPlanDraftsAsync(claim.StepRunId, cancellationToken);
        var missing = authors.Where(a => kept.All(k => k.Author != a.Author)).ToList();
        var leaseLost = false;
        async Task<(PlanDraft? Draft, string? Error, bool Limited)> WriteAsync((PlanAuthor Author, string Model, Effort? Effort) author)
        {
            var label = author.Author == PlanAuthor.First ? "plan 1" : "plan 2";
            try
            {
                var executor = StepCatalog.ForModel(author.Model);
                if (!_backends.TryGetValue(executor, out var backend))
                {
                    return (null, $"{label}: no agent backend for {executor}", false);
                }

                var request = Request(author.Model, author.Effort, invocation, author.Author == PlanAuthor.First ? "-plan1" : "-plan2");
                var (result, output) = await RunAgentAsync(backend, claim, request, invocation, lost.Token, label);
                if (result.Outcome != RunOutcome.Succeeded || output is null)
                {
                    return (null, $"{label} ({author.Model}) {result.Outcome}: {result.Error}", HitLimit(result));
                }

                var draft = new PlanDraft(author.Author, executor == Executor.Codex ? "codex" : "claude", author.Model, claim.Attempt, output.Value.GetRawText());
                if (!await runs.AddPlanDraftAsync(claim.TaskId, claim.StepRunId, worker, draft, result.SessionId, RelativeLogPath(request), cancellationToken))
                {
                    // The step is no longer this worker's: its plan must not reach the next attempt.
                    leaseLost = true;
                    return (null, $"{label}: lease lost", false);
                }

                return (draft, null, false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One plan's crash must not cost the other plan or the last attempt's fallback.
                return (null, $"{label} ({author.Model}): {e.GetType().Name}: {e.Message}", false);
            }
        }

        // Two sessions of one CLI would share its skill folders in the worktree, so they take turns.
        var sideBySide = missing.Select(a => StepCatalog.ForModel(a.Model)).Distinct().Count() == missing.Count;
        var written = new List<(PlanDraft? Draft, string? Error, bool Limited)>();
        if (sideBySide)
        {
            written.AddRange(await Task.WhenAll(missing.Select(WriteAsync)));
        }
        else
        {
            foreach (var author in missing)
            {
                written.Add(await WriteAsync(author));
            }
        }

        if (leaseLost || (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
        {
            return StepRunResult.Lost;
        }

        var drafts = kept.Concat(written.Select(w => w.Draft).OfType<PlanDraft>()).OrderBy(d => d.Author).ToList();
        var errors = written.Select(w => w.Error).OfType<string>().ToList();
        if (written.Any(w => w.Limited))
        {
            // A plan stopped by the subscription limit is not a failed plan: the step waits, the other plan stays.
            return await DeferAsync(claim, worker, string.Join("; ", written.Where(w => w.Limited).Select(w => w.Error)), cancellationToken);
        }

        if (drafts.Count == 0 || (errors.Count > 0 && !broker.IsLastAttempt(claim)))
        {
            // The plan that is there stays for the retry; only the missing one runs again.
            return await FailAsync(claim, worker, string.Join("; ", errors), cancellationToken);
        }

        var synthesis = await contracts.BuildSynthesisAsync(context, drafts, cancellationToken);
        var model = settings.Synthesis?.Model ?? settings.Model!;
        if (!_backends.TryGetValue(StepCatalog.ForModel(model), out var synthesizer))
        {
            return await FailAsync(claim, worker, $"no agent backend for the synthesis model '{model}'", cancellationToken);
        }

        var (merged, answer) = await RunAgentAsync(
            synthesizer, claim, Request(model, settings.Synthesis?.Effort ?? settings.Effort, synthesis, "-synthesis"), synthesis, lost.Token, SynthesisLabel);
        if (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return StepRunResult.Lost;
        }

        if (merged.Outcome != RunOutcome.Succeeded && HitLimit(merged))
        {
            return await DeferAsync(claim, worker, LimitReason("synthesis", merged), cancellationToken);
        }

        if (merged.Outcome != RunOutcome.Succeeded || answer is null)
        {
            return await FailAsync(claim, worker, $"synthesis {merged.Outcome}: {merged.Error}", cancellationToken);
        }

        // The human who approves the plan sees what it was merged from; the steps after it get the plan only.
        var stored = JsonNode.Parse(answer.Value.GetRawText())!.AsObject();
        stored["drafts"] = new JsonArray([.. authors.Select(a => (JsonNode)new JsonObject
        {
            ["author"] = a.Author == PlanAuthor.First ? "first" : "second",
            ["model"] = a.Model,
            ["plan"] = drafts.FirstOrDefault(d => d.Author == a.Author) is { } d ? JsonNode.Parse(d.PlanJson) : null,
            ["error"] = drafts.Any(d => d.Author == a.Author) ? null : string.Join("; ", errors),
        })]);
        var verdict = contracts.ReadVerdict(context, answer.Value);
        var learnings = memory is null || context.Project.EvalRunId is not null ? null : await memory.ReadAsync(context, answer.Value, lost.Token);
        return await broker.CompleteAsync(claim, worker, verdict, stored.ToJsonString(), Save(claim, learnings), cancellationToken)
            ? StepRunResult.Completed
            : StepRunResult.Lost;
    }

    /// <summary>
    /// A step's learnings are saved with its completion, so a worker that lost the step saves nothing. Steps of an eval
    /// run learn nothing: the run must not change what the factory knows (ADR-0016).
    /// </summary>
    private static Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? Save(ClaimedStep claim, StepLearnings? learnings) =>
        learnings is null ? null : (connection, transaction, ct) => MemoryRepository.SaveStepAsync(connection, transaction, claim.TaskId, claim.StepRunId, learnings, ct);

    private async Task<StepRunResult> FailAsync(ClaimedStep claim, string worker, string error, CancellationToken cancellationToken) =>
        await broker.FailAsync(claim, worker, error, cancellationToken) ? StepRunResult.Failed : StepRunResult.Lost;

    private async Task<StepRunResult> DeferAsync(ClaimedStep claim, string worker, string reason, CancellationToken cancellationToken) =>
        await broker.DeferAsync(claim, worker, reason, cancellationToken) ? StepRunResult.WaitingForLimit : StepRunResult.Lost;

    /// <summary>
    /// The run stopped because the subscription said no or the provider was down: the CLI reported a window as
    /// rejected, or its error was a limit, quota, credits or an outage (429, 503, overloaded; T-037). The reading is
    /// already stored, so the worker holds the provider's new steps until the window resets. A login error or a full
    /// context window is not a limit: it fails the step like any other error.
    /// </summary>
    private static bool HitLimit(AgentResult result) =>
        result.Outcome != RunOutcome.Succeeded && (ReportedBlocked(result) || ProviderErrors.IsRepeatable(result.ErrorKind));

    private static bool ReportedBlocked(AgentResult result) =>
        result.RateLimit?.Windows.Any(w => ReadStatus(w.Status) == LimitStatus.Blocked) == true;

    private static string LimitReason(string who, AgentResult result) =>
        result.ErrorKind == ProviderErrorKind.Transient && !ReportedBlocked(result)
            ? $"{who} provider unavailable: {result.Error}"
            : $"{who} subscription limit: {result.Error}";

    private async Task<FactoryProfile> LoadProfileAsync(long projectId, int version, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetVersionAsync(projectId, version, cancellationToken)
            ?? throw new InvalidOperationException($"Project {projectId} has no profile version {version}.");
        return ProfileLoader.FromJson(stored.ProfileJson).Profile
            ?? throw new InvalidOperationException($"Stored profile {version} of project {projectId} is invalid.");
    }

    /// <summary>
    /// The project's stored files when it reads them from the factory (T-036): the latest version, pinned on the step
    /// run so runs can be compared and a rerun of the step (Planning resuming its drafts) keeps the same files. Null
    /// (and nothing recorded) when the files come from the repository.
    /// </summary>
    private async Task<StoredFiles?> StoredFilesAsync(ClaimedStep claim, long projectId, CancellationToken cancellationToken)
    {
        if (projectFiles is null || await projectFiles.GetSourceAsync(projectId, cancellationToken) != FilesSource.Factory)
        {
            return null;
        }

        var latest = await projectFiles.GetVersionAsync(projectId, cancellationToken: cancellationToken);
        var pinned = await projectFiles.PinStepFilesVersionAsync(claim.StepRunId, latest?.Version ?? 0, cancellationToken);
        return new StoredFiles(pinned, pinned == 0 ? ProjectFileTree.Empty : await projectFiles.GetFilesAsync(projectId, pinned, cancellationToken));

    }

    /// <summary>Implement, Write tests and agent custom steps change code; the others only read it.</summary>
    public static bool WritesCode(StepRef step, FactoryProfile profile) => step.Kind switch
    {
        StepKind.Implement or StepKind.WriteTests => true,
        // The security review is the change's last check: an agent step after it only reads, so nothing reaches the
        // branch or the pull request unchecked.
        StepKind.Custom => profile.CustomSteps.Any(c => c.Name == step.CustomId && c.Kind == CustomStepKind.Agent
            && !(BuiltinStep.TryParse(c.After, out var after) && after is StepKind.SecurityReview or StepKind.ReleaseNotes or StepKind.Publish)),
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
            StepKind.ReleaseNotes => steps.ReleaseNotes,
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
    internal static LimitStatus ReadStatus(string status) => status switch
    {
        "rejected" or "blocked" => LimitStatus.Blocked,
        _ when status.Contains("warning", StringComparison.OrdinalIgnoreCase) => LimitStatus.NearLimit,
        _ => LimitStatus.Allowed,
    };
}
