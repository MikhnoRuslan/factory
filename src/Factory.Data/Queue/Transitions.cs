using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data.Queue;

/// <summary>
/// Task state changes shared by the step queue and the engine. Every method runs inside the caller's transaction.
/// </summary>
/// <remarks>
/// Lock order, the same in every transaction that changes a task: the project's advisory lock, then step run rows,
/// then task rows. Admission and every transition of a project's tasks hold the project lock, so they serialize per
/// project and cannot deadlock with each other. Claiming a step only tries the project lock (it never waits for it
/// while holding a step row).
/// </remarks>
internal static class Transitions
{
    /// <summary>Key space of the project locks (two-int form; it does not overlap the migration lock's bigint key).</summary>
    private const int ProjectLockSpace = 1;

    public static async Task LockProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@space, @key)", connection, transaction);
        command.Parameters.AddWithValue("space", ProjectLockSpace);
        command.Parameters.AddWithValue("key", LockKey(projectId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<bool> TryLockProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@space, @key)", connection, transaction);
        command.Parameters.AddWithValue("space", ProjectLockSpace);
        command.Parameters.AddWithValue("key", LockKey(projectId));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Projects whose ids share a key only serialize with each other; that is safe, just slower.</summary>
    private static int LockKey(long projectId) => (int)(projectId % int.MaxValue);

    public static async Task<FactoryTask> LockTaskAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {TaskRepository.Columns} FROM tasks WHERE id = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? TaskRepository.Read(reader)
            : throw new InvalidOperationException($"Task {taskId} does not exist.");
    }

    /// <summary>
    /// Writes the mutable state of a task. The database sets the timestamps: <c>waiting_since</c> when the task starts
    /// waiting for something new, <c>finished_at</c> when it reaches a final status.
    /// </summary>
    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactoryTask task, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE tasks SET
                status = @status,
                next_step = @next_step,
                waiting_since = CASE
                    WHEN @waiting_kind IS NULL THEN NULL
                    WHEN waiting_kind IS DISTINCT FROM @waiting_kind THEN now()
                    ELSE waiting_since END,
                waiting_kind = @waiting_kind,
                waiting = @waiting,
                pause_requested = @pause_requested,
                critic_round = @critic_round,
                fix_count = @fix_count,
                in_fix = @in_fix,
                replanned = @replanned,
                profile_version = @profile_version,
                outcome = @outcome,
                stop_code = @stop_code,
                stop_reason = @stop_reason,
                chosen_round = @chosen_round,
                reset_to = @reset_to,
                pr_url = @pr_url,
                finished_at = CASE WHEN @status IN ('done', 'stopped', 'cancelled') THEN coalesce(finished_at, now()) END,
                updated_at = now()
            WHERE id = @id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", task.Id);
        command.Parameters.AddWithValue("status", DbValues.TaskStatus.ToDb(task.Status));
        command.Parameters.Add(Text("next_step", task.NextStep));
        command.Parameters.Add(Text("waiting_kind", task.WaitingKind is { } kind ? DbValues.WaitingKind.ToDb(kind) : null));
        command.Parameters.Add(new NpgsqlParameter("waiting", NpgsqlDbType.Jsonb) { Value = (object?)task.WaitingJson ?? DBNull.Value });
        command.Parameters.AddWithValue("pause_requested", task.PauseRequested);
        command.Parameters.AddWithValue("critic_round", task.CriticRound);
        command.Parameters.AddWithValue("fix_count", task.FixCount);
        command.Parameters.AddWithValue("in_fix", task.InFix);
        command.Parameters.AddWithValue("replanned", task.Replanned);
        command.Parameters.Add(new NpgsqlParameter("profile_version", NpgsqlDbType.Integer) { Value = (object?)task.ProfileVersion ?? DBNull.Value });
        command.Parameters.Add(Text("outcome", task.Outcome is { } outcome ? DbValues.TaskOutcome.ToDb(outcome) : null));
        command.Parameters.Add(Text("stop_code", task.StopCode is { } code ? DbValues.StopCode.ToDb(code) : null));
        command.Parameters.Add(Text("stop_reason", task.StopReason));
        command.Parameters.Add(new NpgsqlParameter("chosen_round", NpgsqlDbType.Integer) { Value = (object?)task.ChosenRound ?? DBNull.Value });
        command.Parameters.Add(Text("reset_to", task.ResetTo));
        command.Parameters.Add(Text("pr_url", task.PrUrl));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The result of the task's last successful Publish PR, if any.</summary>
    private static async Task<string?> LastPublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT result::text FROM step_runs WHERE task_id = @task AND kind = 'publish' AND status = 'succeeded' ORDER BY id DESC LIMIT 1",
            connection,
            transaction);
        command.Parameters.AddWithValue("task", taskId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public static Task<TaskEvent> EventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long taskId,
        string kind,
        EventActor actor,
        long? stepRunId,
        JsonObject? detail,
        CancellationToken cancellationToken) =>
        TaskRepository.InsertEventAsync(connection, transaction, taskId, kind, actor, stepRunId, detail?.ToJsonString(), cancellationToken);

    /// <summary>Queues a step of the task's route, labelled from the task's profile.</summary>
    public static async Task<long> EnqueueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FactoryTask task,
        StepRef step,
        LoadedProfile profile,
        EventActor actor,
        CancellationToken cancellationToken)
    {
        var spec = StepCatalog.Describe(profile.Profile, step);
        // A stored profile is canonical: every custom step has its stage filled in.
        var stage = step.IsCustom
            ? profile.Profile.CustomSteps.First(c => c.Name == step.CustomId).Stage!.Value
            : Stages.Of(step.Kind);

        long id;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO step_runs (task_id, kind, name, executor, model, effort, status, round, fix)
            VALUES (@task_id, @kind, @name, @executor, @model, @effort, 'queued', @round, @fix)
            RETURNING id
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("task_id", task.Id);
            insert.Parameters.AddWithValue("kind", DbValues.StepKind.ToDb(step.Kind));
            insert.Parameters.AddWithValue("name", spec.Name);
            insert.Parameters.AddWithValue("executor", DbValues.Executor.ToDb(spec.Executor));
            insert.Parameters.Add(Text("model", spec.Model));
            insert.Parameters.Add(Text("effort", spec.Effort is { } effort ? DbValues.Effort.ToDb(effort) : null));
            insert.Parameters.Add(new NpgsqlParameter("round", NpgsqlDbType.Integer)
            {
                Value = stage == Stage.Production ? task.CriticRound : DBNull.Value,
            });
            insert.Parameters.Add(new NpgsqlParameter("fix", NpgsqlDbType.Integer) { Value = task.InFix ? task.FixCount : DBNull.Value });
            id = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await EventAsync(connection, transaction, task.Id, "step_enqueued", actor, id, new JsonObject { ["step"] = step.ToKey() }, cancellationToken);
        return id;
    }

    /// <summary>
    /// Applies a route decision to a locked task: queue the next step (or pause before it), wait for a human, finish, or
    /// stop for a human decision. Returns the task as saved.
    /// </summary>
    public static async Task<FactoryTask> ApplyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FactoryTask task,
        Decision decision,
        LoadedProfile profile,
        StepOutcome? from,
        EventActor actor,
        CancellationToken cancellationToken)
    {
        var state = decision.State;
        var next = task with
        {
            CriticRound = state.CriticRound,
            FixCount = state.FixCount,
            InFix = state.InFix,
            Replanned = state.Replanned,
            WaitingKind = null,
            WaitingJson = null,
            StopCode = null,
            StopReason = null,
        };

        // The judge picked a round: the next steps work on its commit (ADR-0008).
        if (from?.Step == StepRef.Judge && decision is Decision.RunNext
            && PreferredRound(from.ResultJson) is { } round && round <= task.CriticRound
            && await RoundCommitAsync(connection, transaction, task.Id, round, cancellationToken) is { } commit)
        {
            next = next with { ChosenRound = round, ResetTo = commit };
        }

        // Back to Planning instead of a STOP (T-038): a new attempt from the base commit, like a human's restart. The
        // event records the STOP it replaces and where the attempt begins; later steps see only the rounds after it.
        if (decision is Decision.RunNext { Instead: { } instead })
        {
            next = next with { ChosenRound = null, ResetTo = task.BaseCommit };
            await EventAsync(connection, transaction, task.Id, "replanned", actor, null, new JsonObject
            {
                ["code"] = DbValues.StopCode.ToDb(instead.Code),
                ["message"] = instead.Message,
                ["after_step_run"] = await LastStepRunAsync(connection, transaction, task.Id, cancellationToken),
            }, cancellationToken);
        }

        switch (decision)
        {
            case Decision.RunNext run when task.PauseRequested:
                next = next with { Status = FactoryTaskStatus.Paused, NextStep = run.Step.ToKey(), PauseRequested = false };
                await SaveAsync(connection, transaction, next, cancellationToken);
                await EventAsync(connection, transaction, task.Id, "paused", actor, null, new JsonObject { ["next_step"] = next.NextStep }, cancellationToken);
                break;

            case Decision.RunNext run:
                next = next with { Status = FactoryTaskStatus.Running, NextStep = null };
                await SaveAsync(connection, transaction, next, cancellationToken);
                await EnqueueAsync(connection, transaction, next, run.Step, profile, actor, cancellationToken);
                break;

            case Decision.WaitHuman wait:
                next = next with
                {
                    Status = FactoryTaskStatus.WaitingHuman,
                    WaitingKind = wait.Kind,
                    WaitingJson = Waiting(from, null),
                    NextStep = wait.Resume.ToKey(),
                    PauseRequested = false,
                };
                await SaveAsync(connection, transaction, next, cancellationToken);
                var waiting = await EventAsync(connection, transaction, task.Id, "waiting_human", actor, null,
                    new JsonObject { ["kind"] = DbValues.WaitingKind.ToDb(wait.Kind), ["resume"] = next.NextStep }, cancellationToken);
                // The mail to the people who answer goes out with the transition or not at all (T-014).
                await NotificationRepository.EnqueueAsync(connection, transaction, task.Id, waiting.Id, wait.Kind, cancellationToken);
                break;

            case Decision.Done done:
                // Publish PR reports its pull request and whether it was merged right away (T-019); a project's own step
                // may have run after it and ended the route.
                var published = done.Published && await LastPublishAsync(connection, transaction, task.Id, cancellationToken) is { } publishJson
                    ? JsonNode.Parse(publishJson)
                    : null;
                var merged = published?["merged"] is JsonValue mergedValue && mergedValue.TryGetValue<bool>(out var isMerged) && isMerged;
                next = next with
                {
                    Status = FactoryTaskStatus.Done,
                    Outcome = !done.Published ? TaskOutcome.BranchReady : merged ? TaskOutcome.Merged : TaskOutcome.PrOpen,
                    PrUrl = published?["pr_url"] is JsonValue url && url.TryGetValue<string>(out var prUrl) ? prUrl : task.PrUrl,
                    NextStep = null,
                    PauseRequested = false,
                };
                await SaveAsync(connection, transaction, next, cancellationToken);
                await EventAsync(connection, transaction, task.Id, "done", actor, null,
                    new JsonObject { ["outcome"] = DbValues.TaskOutcome.ToDb(next.Outcome!.Value) }, cancellationToken);
                break;

            case Decision.Stopped stopped:
                next = next with
                {
                    Status = FactoryTaskStatus.WaitingHuman,
                    WaitingKind = WaitingKind.Stop,
                    WaitingJson = Waiting(from, stopped.Reason),
                    StopCode = stopped.Reason.Code,
                    StopReason = stopped.Reason.Message,
                    NextStep = null,
                    PauseRequested = false,
                };
                await SaveAsync(connection, transaction, next, cancellationToken);
                var stop = await EventAsync(connection, transaction, task.Id, "stopped", actor, null,
                    new JsonObject { ["code"] = DbValues.StopCode.ToDb(stopped.Reason.Code), ["message"] = stopped.Reason.Message }, cancellationToken);
                await NotificationRepository.EnqueueAsync(connection, transaction, task.Id, stop.Id, WaitingKind.Stop, cancellationToken);
                break;
        }

        return next;
    }

    /// <summary>
    /// Ends a task for good: a technical failure (<see cref="StopCode.StepFailed"/>) or a cancel. Queued and running
    /// steps are cancelled with their leases, so a worker still on one loses it and its result is discarded.
    /// </summary>
    public static async Task<FactoryTask> FinishAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FactoryTask task,
        FactoryTaskStatus status,
        StopReason? reason,
        EventActor actor,
        CancellationToken cancellationToken)
    {
        await CancelOpenStepsAsync(connection, transaction, task.Id, cancellationToken);
        var next = task with
        {
            Status = status,
            Outcome = status == FactoryTaskStatus.Cancelled ? TaskOutcome.Cancelled : TaskOutcome.Stopped,
            StopCode = reason?.Code,
            StopReason = reason?.Message,
            WaitingKind = null,
            WaitingJson = null,
            NextStep = null,
            PauseRequested = false,
        };
        await SaveAsync(connection, transaction, next, cancellationToken);
        var detail = reason is null
            ? null
            : new JsonObject { ["code"] = DbValues.StopCode.ToDb(reason.Code), ["message"] = reason.Message };
        await EventAsync(connection, transaction, task.Id, status == FactoryTaskStatus.Cancelled ? "cancelled" : "failed", actor, null, detail, cancellationToken);
        return next;
    }

    /// <summary>
    /// Cancels the task's queued and running step runs and closes the executions of the running ones. Step rows are
    /// locked before their executions, the order a heartbeat takes them in.
    /// </summary>
    public static async Task CancelOpenStepsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var cancel = new NpgsqlCommand(
            """
            WITH cancelled AS (
                UPDATE step_runs SET status = 'cancelled', lease_owner = NULL, lease_until = NULL, finished_at = now()
                WHERE task_id = @task_id AND status IN ('queued', 'running')
                RETURNING id
            )
            UPDATE step_executions e SET outcome = 'cancelled', finished_at = now()
            FROM cancelled c
            WHERE e.step_run_id = c.id AND e.finished_at IS NULL
            """,
            connection,
            transaction);
        cancel.Parameters.AddWithValue("task_id", taskId);
        await cancel.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A step run of the task that is queued or running: a task paused before its step was claimed keeps it.</summary>
    public static async Task<bool> HasOpenStepAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM step_runs WHERE task_id = @task_id AND status IN ('queued', 'running'))",
            connection,
            transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Starts queued tasks of the project while it has free slots (the profile's <c>tasks.max_parallel</c>). Tasks
    /// waiting for a human or paused take no slot. A task keeps the profile version it was first admitted with.
    /// </summary>
    public static async Task<int> AdmitAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, ProfileCache profiles, CancellationToken cancellationToken)
    {
        var current = await profiles.GetCurrentAsync(connection, transaction, projectId, cancellationToken);

        long running;
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM tasks WHERE project_id = @project_id AND status = 'running'", connection, transaction))
        {
            count.Parameters.AddWithValue("project_id", projectId);
            running = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
        }

        var free = current.Profile.Tasks.MaxParallel - (int)running;
        if (free <= 0)
        {
            return 0;
        }

        var queued = new List<FactoryTask>();
        await using (var select = new NpgsqlCommand(
            $"""
            SELECT {TaskRepository.Columns} FROM tasks
            WHERE project_id = @project_id AND status = 'queued'
            ORDER BY id LIMIT @free
            FOR UPDATE
            """,
            connection,
            transaction))
        {
            select.Parameters.AddWithValue("project_id", projectId);
            select.Parameters.AddWithValue("free", free);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                queued.Add(TaskRepository.Read(reader));
            }
        }

        foreach (var task in queued)
        {
            var profile = task.ProfileVersion is { } version
                ? await profiles.GetAsync(connection, transaction, projectId, version, cancellationToken)
                : current;
            var admitted = task with { Status = FactoryTaskStatus.Running, ProfileVersion = profile.Version, NextStep = null };
            await SaveAsync(connection, transaction, admitted, cancellationToken);
            await EventAsync(connection, transaction, task.Id, "admitted", EventActor.Orchestrator, null,
                new JsonObject { ["profile_version"] = profile.Version }, cancellationToken);

            // A task paused before its step was claimed kept that step run (and its attempt count): it simply becomes
            // claimable again.
            if (!await HasOpenStepAsync(connection, transaction, task.Id, cancellationToken))
            {
                var step = task.NextStep is { } key ? StepRef.FromKey(key) : TaskPipeline.First;
                await EnqueueAsync(connection, transaction, admitted, step, profile, EventActor.Orchestrator, cancellationToken);
            }
        }

        return queued.Count;
    }

    /// <summary>What the human is asked: the step that asked and its result; T-021 shapes it for the UI.</summary>
    private static string Waiting(StepOutcome? from, StopReason? stop)
    {
        var waiting = new JsonObject();
        if (from is not null)
        {
            waiting["step"] = from.Step.ToKey();
            waiting["step_run_id"] = from.StepRunId;
            waiting["result"] = from.ResultJson is null ? null : JsonNode.Parse(from.ResultJson);
        }

        if (stop is not null)
        {
            waiting["stop"] = new JsonObject { ["code"] = DbValues.StopCode.ToDb(stop.Code), ["message"] = stop.Message };
        }

        return waiting.ToJsonString();
    }

    /// <summary>
    /// The commit a critic round ended with: the last code-changing step of that round outside fixes, after the latest
    /// restart or return to Planning (either starts the rounds again).
    /// </summary>
    public static async Task<string?> RoundCommitAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, int round, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT result->>'commit' FROM step_runs
            WHERE task_id = @task_id AND round = @round AND fix IS NULL AND status = 'succeeded' AND result ? 'commit'
              AND id > coalesce((SELECT max((detail->>'after_step_run')::bigint) FROM task_events
                                 WHERE task_id = @task_id AND kind IN ('resolve_stop', 'replanned') AND detail ? 'after_step_run'), 0)
            ORDER BY id DESC LIMIT 1
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("round", round);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>The newest step run of the task: everything after it belongs to a restarted attempt.</summary>
    public static async Task<long> LastStepRunAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT coalesce(max(id), 0) FROM step_runs WHERE task_id = @task_id", connection, transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static int? PreferredRound(string? resultJson) =>
        resultJson is not null
        && JsonNode.Parse(resultJson) is JsonObject result
        && result["preferred_round"] is JsonValue value
        && value.TryGetValue<int>(out var round)
        && round > 0
            ? round
            : null;

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
}

/// <summary>The step whose result led to a transition, for the waiting info.</summary>
internal sealed record StepOutcome(StepRef Step, long StepRunId, string? ResultJson);
