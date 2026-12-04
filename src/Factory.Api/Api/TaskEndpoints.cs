using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Profiles;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Npgsql;

namespace Factory.Api.Api;

/// <summary>
/// Tasks (T-021): read them with steps, logs and acceptance reports; create a manual task; the human actions of the
/// UI. An action is applied by the Orchestrator's own code right away, so the answer carries its result
/// (<c>invalid_state</c> when the task no longer waits for it).
/// </summary>
public static class TaskEndpoints
{
    private const int MaxListed = 200;
    private const int MaxActive = 1000;

    private static readonly FactoryTaskStatus[] Active =
        [FactoryTaskStatus.Queued, FactoryTaskStatus.Running, FactoryTaskStatus.WaitingHuman, FactoryTaskStatus.Paused];

    private static readonly FactoryTaskStatus[] Finished = [FactoryTaskStatus.Done, FactoryTaskStatus.Stopped, FactoryTaskStatus.Cancelled];

    public static void MapTaskEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/tasks", ListAsync);
        api.MapGet("/tasks/{id}", GetAsync);
        api.MapGet("/tasks/{id}/logs", LogsAsync);
        api.MapGet("/tasks/{id}/acceptance", AcceptanceAsync);
        api.MapPost("/tasks", CreateAsync);
        // Answers and plan decisions name the step whose result the human saw (WaitingInfo.stepId): a page left open
        // must not approve a plan that a newer Planning run replaced.
        api.MapPost("/tasks/{id}/answers", (string id, AnswersInput input, ActionRunner actions, CancellationToken ct) =>
            input.Answers is not { Count: > 0 } answers || answers.Any(a => string.IsNullOrWhiteSpace(a.Value))
                ? throw ApiException.Invalid("answers_required")
                : actions.RunAsync(id, HumanActionKind.AnswerQuestions, Seen(new JsonObject
                {
                    ["answers"] = new JsonObject([.. answers.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value.Trim()))]),
                }, input.StepId), ct));
        api.MapPost("/tasks/{id}/plan/approve", (string id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SeenStepInput? input, ActionRunner actions, CancellationToken ct) =>
            actions.RunAsync(id, HumanActionKind.ApprovePlan, Seen([], input?.StepId), ct));
        api.MapPost("/tasks/{id}/plan/changes", (string id, CommentInput input, ActionRunner actions, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(input.Comment)
                ? throw ApiException.Invalid("comment_required")
                : actions.RunAsync(id, HumanActionKind.RequestPlanChanges, Seen(new JsonObject { ["comment"] = input.Comment.Trim() }, input.StepId), ct));
        api.MapPost("/tasks/{id}/stop", (string id, StopActionInput input, ActionRunner actions, CancellationToken ct) =>
            actions.RunAsync(id, HumanActionKind.ResolveStop, StopPayload(input), ct));
        api.MapPost("/tasks/{id}/pause", (string id, ActionRunner actions, CancellationToken ct) => actions.RunAsync(id, HumanActionKind.Pause, null, ct));
        api.MapPost("/tasks/{id}/resume", (string id, ActionRunner actions, CancellationToken ct) => actions.RunAsync(id, HumanActionKind.Resume, null, ct));
        api.MapPost("/tasks/{id}/cancel", (string id, ActionRunner actions, CancellationToken ct) => actions.RunAsync(id, HumanActionKind.Cancel, null, ct));
    }

    private static JsonObject Seen(JsonObject payload, string? stepId)
    {
        if (stepId is not null)
        {
            payload["step_run_id"] = long.TryParse(stepId, NumberStyles.None, CultureInfo.InvariantCulture, out var seen)
                ? seen
                : throw ApiException.Conflict("invalid_state");
        }

        return payload;
    }

    /// <summary>The longest reason a STOP decision keeps; it is one line for a memory fact, not a review.</summary>
    public const int MaxReason = 300;

    private static JsonObject StopPayload(StopActionInput input) => input.Action switch
    {
        "take_round" when input.Round is { } round => WithReason(new JsonObject { ["action"] = "take_round", ["round"] = round }, input.Reason),
        "take_round" => throw ApiException.Invalid("round_unknown", new Dictionary<string, object> { ["round"] = "?" }),
        "restart" when !string.IsNullOrWhiteSpace(input.Hint) => new JsonObject { ["action"] = "restart", ["hint"] = input.Hint.Trim() },
        "restart" => throw ApiException.Invalid("hint_required"),
        "cancel" => new JsonObject { ["action"] = "cancel" },
        _ => throw ApiException.Invalid("invalid_state"),
    };

    /// <summary>The human's reason on one line, cut to <see cref="MaxReason"/> characters; nothing when blank.</summary>
    private static JsonObject WithReason(JsonObject payload, string? reason)
    {
        var line = string.Join(' ', (reason ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length > 0)
        {
            payload["reason"] = line.Length > MaxReason ? line[..MaxReason] : line;
        }

        return payload;
    }

    /// <summary>The latest tasks first; <c>projectId</c> narrows to one project. The total is in <c>X-Total-Count</c>.</summary>
    private static async Task<IReadOnlyList<TaskDto>> ListAsync(
        HttpContext http, TaskRepository tasks, TaskViews views, QueueReasons queue, string? projectId, int? offset, int? limit,
        CancellationToken cancellationToken)
    {
        var project = projectId is null ? (long?)null : TaskViews.ParseId(projectId, "project_unknown");
        IReadOnlyList<FactoryTask> items;
        long total;
        if (offset is not null || limit is not null)
        {
            var page = await tasks.ListAsync(new TaskFilter(project), Math.Max(offset ?? 0, 0), Math.Clamp(limit ?? MaxListed, 1, MaxListed), cancellationToken);
            (items, total) = (page.Items, page.Total);
        }
        else
        {
            // Without paging: every unfinished task (the inbox and the dashboard must see them all) and the latest
            // finished ones.
            var active = await tasks.ListAsync(new TaskFilter(project, Active), 0, MaxActive, cancellationToken);
            var finished = await tasks.ListAsync(new TaskFilter(project, Finished), 0, MaxListed, cancellationToken);
            items = [.. active.Items.Concat(finished.Items).OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)];
            total = active.Total + finished.Total;
        }

        http.Response.Headers["X-Total-Count"] = total.ToString(CultureInfo.InvariantCulture);
        var reasons = await queue.LoadAsync(cancellationToken);
        var list = new List<TaskDto>();
        foreach (var task in items)
        {
            list.Add(await views.ViewAsync(task, reasons(task.ProjectId), cancellationToken));
        }

        return list;
    }

    private static async Task<TaskDto> GetAsync(string id, TaskRepository tasks, TaskViews views, QueueReasons queue, CancellationToken cancellationToken)
    {
        var task = await RequireAsync(tasks, id, cancellationToken);
        return await views.ViewAsync(task, (await queue.LoadAsync(cancellationToken))(task.ProjectId), cancellationToken);
    }

    private static async Task<IReadOnlyList<LogLineDto>> LogsAsync(string id, long? after, TaskRepository tasks, AgentRunRepository runs, CancellationToken cancellationToken)
    {
        var task = await RequireAsync(tasks, id, cancellationToken);
        var lines = await runs.ListLogsAsync(task.Id, after ?? 0, cancellationToken);
        return [.. lines.Select(ToDto)];
    }

    public static LogLineDto ToDto(AgentLogEntry line) => new(
        line.Id, line.At.ToUnixTimeMilliseconds(), TaskViews.Id(line.StepRunId), line.Kind.ToString().ToLowerInvariant(), line.Text);

    private static async Task<IResult> AcceptanceAsync(
        string id, TaskRepository tasks, AcceptanceReportRepository reports, HumanActionRepository steps, CancellationToken cancellationToken)
    {
        var task = await RequireAsync(tasks, id, cancellationToken);
        var latest = (await reports.ListAsync(task.Id, cancellationToken)).MaxBy(r => r.Iteration);
        if (latest is null)
        {
            return Results.NoContent();
        }

        var review = AcceptanceViews.ReviewOf(latest, await steps.ListStepRunsAsync(task.Id, cancellationToken));
        return Results.Ok(AcceptanceViews.ToDto(latest, review));
    }

    private static async Task<IResult> CreateAsync(
        NewTaskInput input, ClaimsPrincipal user, ProjectRepository projects, TaskRepository tasks, TaskEngine engine, TaskViews views,
        QueueReasons queue, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(input.ProjectId ?? "", "project_unknown");
        var project = await projects.GetAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", input.ProjectId);
        if (string.IsNullOrWhiteSpace(input.Title))
        {
            throw ApiException.Invalid("title_required");
        }

        // Always a new branch from the default one (T-047): never the default branch itself, never one an unfinished
        // task has or asked for. A branch that exists elsewhere gets a suffix when the task starts.
        var branch = string.IsNullOrWhiteSpace(input.Branch) ? null : input.Branch.Trim();
        if (branch is not null)
        {
            if (!TaskBranches.IsValidName(branch))
            {
                throw ApiException.Invalid("branch_name_invalid", new Dictionary<string, object> { ["branch"] = branch });
            }

            if (branch == project.DefaultBranch)
            {
                throw ApiException.Invalid("branch_is_default", new Dictionary<string, object> { ["branch"] = branch });
            }

            if (await tasks.BranchInUseAsync(projectId, branch, cancellationToken))
            {
                throw ApiException.Conflict("branch_taken", new Dictionary<string, object> { ["branch"] = branch });
            }
        }

        FactoryTask task;
        try
        {
            (task, _) = await tasks.AddAsync(
                new NewTask(projectId, TaskSource.Manual, null, input.Title.Trim(), input.Description?.Trim() ?? "", Access.ActorOf(user), branch), cancellationToken);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The project was deleted after the check above.
            throw ApiException.NotFound("project_unknown", input.ProjectId);
        }

        await engine.AdmitAllAsync(cancellationToken);
        task = await tasks.GetAsync(task.Id, cancellationToken) ?? task;
        return Results.Created($"/api/tasks/{task.Id}", await views.ViewAsync(task, (await queue.LoadAsync(cancellationToken))(task.ProjectId), cancellationToken));
    }

    public static async Task<FactoryTask> RequireAsync(TaskRepository tasks, string id, CancellationToken cancellationToken) =>
        await tasks.GetAsync(TaskViews.ParseId(id, "task_unknown"), cancellationToken) ?? throw ApiException.NotFound("task_unknown", id);
}

/// <summary>Records a human action and applies it at once, so the caller learns whether the task took it.</summary>
public sealed class ActionRunner(TaskRepository tasks, HumanActionRepository actions, TaskEngine engine, IHttpContextAccessor http)
{
    /// <summary>How long the answer waits for the action to be applied when the Orchestrator's loop holds it.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    public async Task<IResult> RunAsync(string id, HumanActionKind kind, JsonObject? payload, CancellationToken cancellationToken)
    {
        var task = await TaskEndpoints.RequireAsync(tasks, id, cancellationToken);
        // Recorded with who did it: the signed-in user in server mode, "local" without sign-in (T-025).
        var action = await actions.AddAsync(task.Id, kind, payload?.ToJsonString(), Access.ActorOf(http.HttpContext?.User), cancellationToken);

        // Applied here at once; when the Orchestrator's loop took the action first (it skips locked rows), its answer
        // is waited for, so a rejection is never reported as success.
        var applied = await actions.GetAsync(action.Id, cancellationToken);
        var deadline = DateTimeOffset.UtcNow + Wait;
        while (applied is { ConsumedAt: null } && DateTimeOffset.UtcNow < deadline)
        {
            await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
            applied = await actions.GetAsync(action.Id, cancellationToken);
            if (applied is { ConsumedAt: null })
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        return applied switch
        {
            { Result: HumanActionResult.Rejected, Error: var error } => throw Rejected(id, kind, error, payload),
            { ConsumedAt: null } => throw new ApiException(StatusCodes.Status503ServiceUnavailable, "action_pending", new Dictionary<string, object> { ["id"] = id }),
            _ => Results.NoContent(),
        };
    }

    /// <summary>The Orchestrator's reason as the UI's code: incomplete answers, a round it cannot take, a changed state.</summary>
    private static ApiException Rejected(string id, HumanActionKind kind, string? error, JsonObject? payload) => error switch
    {
        "invalid_payload" when kind == HumanActionKind.AnswerQuestions => ApiException.Invalid("answers_required"),
        "round_unknown" => ApiException.Conflict("round_unknown", new Dictionary<string, object> { ["round"] = payload?["round"]?.ToString() ?? "?" }),
        "hint_required" or "comment_required" => ApiException.Invalid(error),
        _ => ApiException.Conflict("invalid_state", new Dictionary<string, object> { ["id"] = id }),
    };
}

/// <summary>Why a queued task waits (UI: <c>QueueReason</c>): its project's slots are full, or it is next in line.</summary>
public sealed class QueueReasons(ApiReadRepository reads, ProfileRepository profiles)
{
    public async Task<Func<long, QueueReasonDto>> LoadAsync(CancellationToken cancellationToken)
    {
        var running = await reads.RunningPerProjectAsync(cancellationToken);
        var capacity = new Dictionary<long, int>();
        foreach (var projectId in running.Keys)
        {
            var current = await profiles.GetCurrentAsync(projectId, cancellationToken);
            capacity[projectId] = current is null ? 1 : ProfileLoader.FromJson(current.ProfileJson).Profile?.Tasks.MaxParallel ?? 1;
        }

        return projectId => running.TryGetValue(projectId, out var count) && count >= capacity.GetValueOrDefault(projectId, 1)
            ? new QueueReasonDto("no_free_slot", count, capacity.GetValueOrDefault(projectId, 1))
            : new QueueReasonDto("waiting_for_slot");
    }
}
