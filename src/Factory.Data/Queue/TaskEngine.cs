using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Npgsql;

namespace Factory.Data.Queue;

/// <summary>
/// The Orchestrator's side of the queue: admission of queued tasks, tasks whose step used up its attempts on dead
/// workers, and human actions. Each unit of work is its own transaction under the project lock.
/// </summary>
public sealed class TaskEngine(NpgsqlDataSource dataSource, ProfileCache profiles, OrchestrationOptions options)
{
    /// <summary>Starts queued tasks of every project that has free slots. Returns how many were admitted.</summary>
    public async Task<int> AdmitAllAsync(CancellationToken cancellationToken = default)
    {
        var admitted = 0;
        foreach (var projectId in await ProjectsAsync("SELECT DISTINCT project_id FROM tasks WHERE status = 'queued'", cancellationToken))
        {
            admitted += await AdmitAsync(projectId, cancellationToken);
        }

        return admitted;
    }

    public async Task<int> AdmitAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Transitions.LockProjectAsync(connection, transaction, projectId, cancellationToken);
        var admitted = await Transitions.AdmitAsync(connection, transaction, projectId, profiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return admitted;
    }

    /// <summary>
    /// Fails tasks whose running step lost its lease on the last allowed attempt: every execution died, so the step
    /// would kill the next worker too. Returns how many tasks failed.
    /// </summary>
    public async Task<int> FailExhaustedStepsAsync(CancellationToken cancellationToken = default)
    {
        var failed = 0;
        foreach (var (stepRunId, taskId, projectId) in await ExhaustedStepsAsync(cancellationToken))
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await Transitions.LockProjectAsync(connection, transaction, projectId, cancellationToken);

            // What the earlier attempts ended with, read before the row is overwritten: only the last one may have died.
            var (lastError, failedAttempts) = await AttemptErrorsAsync(connection, transaction, stepRunId, cancellationToken);

            string? step = null;
            await using (var fail = new NpgsqlCommand(
                """
                UPDATE step_runs
                SET status = 'failed', error = 'lease expired on every attempt', lease_owner = NULL, lease_until = NULL,
                    finished_at = clock_timestamp()
                WHERE id = @id AND status = 'running' AND lease_until < clock_timestamp() AND attempt - limit_waits >= @max_attempts
                RETURNING CASE WHEN kind = 'custom' THEN 'custom:' || name ELSE kind END
                """,
                connection,
                transaction))
            {
                fail.Parameters.AddWithValue("id", stepRunId);
                fail.Parameters.AddWithValue("max_attempts", options.MaxAttempts);
                step = (string?)await fail.ExecuteScalarAsync(cancellationToken);
            }

            // Re-checked under the lock: a late heartbeat or completion may have won.
            if (step is not null)
            {
                var task = await Transitions.LockTaskAsync(connection, transaction, taskId, cancellationToken);
                await Transitions.EventAsync(connection, transaction, taskId, "step_failed", EventActor.Orchestrator, stepRunId,
                    new JsonObject { ["attempt"] = options.MaxAttempts, ["error"] = "lease expired on every attempt" }, cancellationToken);
                var reason = new StopReason(StopCode.StepFailed, ExhaustedMessage(step, options.MaxAttempts, failedAttempts, lastError));
                await Transitions.FinishAsync(connection, transaction, task, FactoryTaskStatus.Stopped, reason, EventActor.Orchestrator, cancellationToken);
                await Transitions.AdmitAsync(connection, transaction, projectId, profiles, cancellationToken);
                failed++;
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return failed;
    }

    /// <summary>
    /// Why a step used up its attempts when its last worker died: from the attempts' own ends, so a step that failed
    /// with an error twice and then lost its worker is not reported as three dead workers.
    /// </summary>
    public static string ExhaustedMessage(string step, int attempts, int failedAttempts, string? lastError)
    {
        var failed = Math.Clamp(failedAttempts, 0, attempts);
        if (failed == 0 || string.IsNullOrWhiteSpace(lastError))
        {
            return $"{step}: the worker died on all {attempts} attempts";
        }

        var died = attempts - failed;
        var dead = died == 1 ? "the last one" : string.Create(CultureInfo.InvariantCulture, $"{died} of them");
        return string.Create(CultureInfo.InvariantCulture, $"{step} failed {failed} of {attempts} attempts: {lastError}; the worker died on {dead}");
    }

    private static async Task<(string? LastError, int FailedAttempts)> AttemptErrorsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long stepRunId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT v.detail->>'error' FROM task_events v
                    WHERE v.task_id = s.task_id AND v.step_run_id = s.id AND v.kind IN ('step_retry', 'step_failed')
                    ORDER BY v.id DESC LIMIT 1),
                   (SELECT count(*) FROM step_executions e WHERE e.step_run_id = s.id AND e.outcome = 'failed')::int
            FROM step_runs s WHERE s.id = @id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", stepRunId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1))
            : (null, 0);
    }

    /// <summary>Applies pending human actions in order, each with its transition; returns how many were consumed.</summary>
    public async Task<int> ApplyHumanActionsAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        var consumed = 0;
        while (consumed < limit && await ApplyNextHumanActionAsync(cancellationToken))
        {
            consumed++;
        }

        return consumed;
    }

    private async Task<bool> ApplyNextHumanActionAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        HumanAction action;
        long projectId;
        await using (var next = new NpgsqlCommand(
            """
            SELECT a.id, a.task_id, a.kind, a.payload::text, a.actor, a.at, t.project_id
            FROM human_actions a JOIN tasks t ON t.id = a.task_id
            WHERE a.consumed_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM human_actions b WHERE b.task_id = a.task_id AND b.consumed_at IS NULL AND b.id < a.id)
            ORDER BY a.id
            FOR UPDATE OF a SKIP LOCKED
            LIMIT 1
            """,
            connection,
            transaction))
        {
            await using var reader = await next.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return false;
            }

            action = new HumanAction(
                reader.GetInt64(0), reader.GetInt64(1), DbValues.HumanActionKind.FromDb(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5),
                null, null, null);
            projectId = reader.GetInt64(6);
        }

        await Transitions.LockProjectAsync(connection, transaction, projectId, cancellationToken);
        var task = await Transitions.LockTaskAsync(connection, transaction, action.TaskId, cancellationToken);
        var payload = action.PayloadJson is null ? new JsonObject() : JsonNode.Parse(action.PayloadJson) as JsonObject;

        // A malformed payload is rejected, not retried forever: the loop must get to the actions after it.
        var error = payload is null ? "invalid_payload" : await ApplyAsync(connection, transaction, task, action, payload, cancellationToken);

        await using (var consume = new NpgsqlCommand(
            "UPDATE human_actions SET consumed_at = now(), result = @result, error = @error WHERE id = @id",
            connection,
            transaction))
        {
            consume.Parameters.AddWithValue("result", DbValues.HumanActionResult.ToDb(error is null ? HumanActionResult.Applied : HumanActionResult.Rejected));
            consume.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
            consume.Parameters.AddWithValue("id", action.Id);
            await consume.ExecuteNonQueryAsync(cancellationToken);
        }

        if (error is not null)
        {
            await Transitions.EventAsync(connection, transaction, task.Id, "human_action_rejected", EventActor.Orchestrator, null,
                new JsonObject { ["action"] = DbValues.HumanActionKind.ToDb(action.Kind), ["error"] = error }, cancellationToken);
        }

        await Transitions.AdmitAsync(connection, transaction, projectId, profiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Applies one action to the locked task; returns an error code when the task's state does not allow it.</summary>
    private async Task<string?> ApplyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FactoryTask task, HumanAction action, JsonObject payload, CancellationToken cancellationToken)
    {
        var kind = DbValues.HumanActionKind.ToDb(action.Kind);

        // An action can name the step whose result the human saw (T-021): a stale page must not approve a plan, or
        // answer questions, that a newer run of the step replaced meanwhile.
        if (payload["step_run_id"] is JsonValue seen && seen.TryGetValue<long>(out var seenStep)
            && WaitingStepRun(task.WaitingJson) != seenStep)
        {
            return "invalid_state";
        }

        var detail = new JsonObject { ["actor"] = action.Actor };
        foreach (var (key, value) in payload)
        {
            detail[key] = value?.DeepClone();
        }

        switch (action.Kind)
        {
            case HumanActionKind.AnswerQuestions when task.WaitingKind == WaitingKind.Answers && !AreAnswers(payload["answers"], task.WaitingJson):
                return "invalid_payload";

            case HumanActionKind.AnswerQuestions when task.WaitingKind == WaitingKind.Answers:
            case HumanActionKind.ApprovePlan when task.WaitingKind == WaitingKind.PlanApproval:
                // Back to admission at the step the route resumes with; the answers stay in the journal for the next
                // step's context package.
                await ResumeAsync(connection, transaction, task with { Status = FactoryTaskStatus.Queued }, kind, detail, cancellationToken);
                return null;

            case HumanActionKind.RequestPlanChanges when task.WaitingKind == WaitingKind.PlanApproval:
                if (string.IsNullOrWhiteSpace(Text(payload, "comment")))
                {
                    return "comment_required";
                }

                await ResumeAsync(connection, transaction, task with { Status = FactoryTaskStatus.Queued, NextStep = StepRef.Planning.ToKey() },
                    kind, detail, cancellationToken);
                return null;

            case HumanActionKind.ResolveStop when task.WaitingKind == WaitingKind.Stop:
                return await ResolveStopAsync(connection, transaction, task, payload, kind, detail, cancellationToken);

            case HumanActionKind.Pause:
                return await PauseAsync(connection, transaction, task, detail, cancellationToken);

            case HumanActionKind.Resume when task.Status == FactoryTaskStatus.Paused:
                await ResumeAsync(connection, transaction, task with { Status = FactoryTaskStatus.Queued }, "resumed", detail, cancellationToken);
                return null;

            case HumanActionKind.Resume when task.PauseRequested:
                // Resumed before the running step finished: the pause never takes effect.
                await Transitions.SaveAsync(connection, transaction, task with { PauseRequested = false }, cancellationToken);
                await Transitions.EventAsync(connection, transaction, task.Id, "resumed", EventActor.Human, null, detail, cancellationToken);
                return null;

            case HumanActionKind.Cancel when task.Status is not (FactoryTaskStatus.Done or FactoryTaskStatus.Cancelled or FactoryTaskStatus.Stopped):
                await Transitions.FinishAsync(connection, transaction, task, FactoryTaskStatus.Cancelled, null, EventActor.Human, cancellationToken);
                return null;

            default:
                return "invalid_state";
        }
    }

    private async Task<string?> ResolveStopAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FactoryTask task, JsonObject payload, string kind, JsonObject detail,
        CancellationToken cancellationToken)
    {
        StopResolution resolution;
        switch (Text(payload, "action"))
        {
            case "take_round" when payload["round"] is JsonValue round && round.TryGetValue<int>(out var number):
                resolution = new StopResolution.TakeRound(number);
                break;
            case "take_round":
                return "round_unknown";
            case "restart" when !string.IsNullOrWhiteSpace(Text(payload, "hint")):
                resolution = new StopResolution.Restart(Text(payload, "hint")!);
                break;
            case "restart":
                return "hint_required";
            case "cancel":
                await Transitions.FinishAsync(connection, transaction, task, FactoryTaskStatus.Cancelled, null, EventActor.Human, cancellationToken);
                return null;
            default:
                return "invalid_state";
        }

        // The journal keeps what the human chose and over which STOP, so the task's history can show the decision and
        // project memory can learn from it (T-038).
        detail["action"] = resolution is StopResolution.TakeRound ? "take_round" : "restart";
        detail["stop"] = DbValues.StopCode.ToDb(task.StopCode!.Value);
        if (resolution is StopResolution.TakeRound chosen)
        {
            detail["round"] = chosen.Round;
        }

        var profile = await profiles.GetAsync(connection, transaction, task.ProjectId, task.ProfileVersion!.Value, cancellationToken);
        Decision decision;
        try
        {
            decision = profile.Pipeline.ResolveStop(task.StopCode!.Value, resolution,
                new RouteState(task.Source, task.CriticRound, task.FixCount, task.InFix, task.Replanned, task.RiskLevel));
        }
        catch (ArgumentException)
        {
            return "round_unknown";
        }

        // The decision always names a next step; the task goes back to admission with it. Taking a round moves the
        // worktree to that round's commit; a restart starts from the base commit, and later steps see only the rounds
        // after it (the event records where the restart begins).
        var next = (Decision.RunNext)decision;
        string? resetTo;
        if (resolution is StopResolution.TakeRound take)
        {
            resetTo = await Transitions.RoundCommitAsync(connection, transaction, task.Id, take.Round, cancellationToken);
            if (resetTo is null)
            {
                return "round_unknown";
            }
        }
        else
        {
            resetTo = task.BaseCommit;
            detail["after_step_run"] = await Transitions.LastStepRunAsync(connection, transaction, task.Id, cancellationToken);
        }

        var resumed = task with
        {
            Status = FactoryTaskStatus.Queued,
            NextStep = next.Step.ToKey(),
            CriticRound = next.NewState.CriticRound,
            FixCount = next.NewState.FixCount,
            InFix = next.NewState.InFix,
            ChosenRound = resolution is StopResolution.TakeRound taken ? taken.Round : null,
            ResetTo = resetTo,
            StopCode = null,
            StopReason = null,
        };
        await ResumeAsync(connection, transaction, resumed, kind, detail, cancellationToken);
        return null;
    }

    /// <summary>
    /// Pause: a task whose step nobody claimed yet stops at once (the step run stays queued, unclaimable while the task
    /// is not running, and keeps its attempt count); a task whose step is running finishes the step and pauses before
    /// the next one (ADR-0001).
    /// </summary>
    private static async Task<string?> PauseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FactoryTask task, JsonObject detail, CancellationToken cancellationToken)
    {
        if (task.Status == FactoryTaskStatus.Queued)
        {
            await Transitions.SaveAsync(connection, transaction, task with { Status = FactoryTaskStatus.Paused }, cancellationToken);
            await Transitions.EventAsync(connection, transaction, task.Id, "paused", EventActor.Human, null, detail, cancellationToken);
            return null;
        }

        if (task.Status != FactoryTaskStatus.Running || task.PauseRequested)
        {
            return "invalid_state";
        }

        if (!await HasRunningStepAsync(connection, transaction, task.Id, cancellationToken))
        {
            await Transitions.SaveAsync(connection, transaction, task with { Status = FactoryTaskStatus.Paused }, cancellationToken);
            await Transitions.EventAsync(connection, transaction, task.Id, "paused", EventActor.Human, null, detail, cancellationToken);
        }
        else
        {
            await Transitions.SaveAsync(connection, transaction, task with { PauseRequested = true }, cancellationToken);
            await Transitions.EventAsync(connection, transaction, task.Id, "pause_requested", EventActor.Human, null, detail, cancellationToken);
        }

        return null;
    }

    private static async Task ResumeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FactoryTask task, string kind, JsonObject detail, CancellationToken cancellationToken)
    {
        var queued = task with { WaitingKind = null, WaitingJson = null, PauseRequested = false };
        await Transitions.SaveAsync(connection, transaction, queued, cancellationToken);
        await Transitions.EventAsync(connection, transaction, task.Id, kind, EventActor.Human, null, detail, cancellationToken);
    }

    private static async Task<bool> HasRunningStepAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM step_runs WHERE task_id = @task_id AND status = 'running')", connection, transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Answers are an object of question id to answer text, one for every question asked.</summary>
    private static bool AreAnswers(JsonNode? answers, string? waitingJson)
    {
        if (answers is not JsonObject map || !map.All(a => a.Value is JsonValue value && value.TryGetValue<string>(out _)))
        {
            return false;
        }

        var asked = (waitingJson is null ? null : JsonNode.Parse(waitingJson))?["result"]?["questions"] as JsonArray ?? [];
        return asked.OfType<JsonObject>()
            .Select(q => q["id"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : null)
            .OfType<string>()
            .All(id => map[id] is JsonValue answer && !string.IsNullOrWhiteSpace(answer.GetValue<string>()));
    }

    /// <summary>The step run whose result the task waits on, from its <c>waiting_json</c>.</summary>
    private static long? WaitingStepRun(string? waitingJson) =>
        (waitingJson is null ? null : JsonNode.Parse(waitingJson))?["step_run_id"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : null;

    /// <summary>A string field of a payload, or null when it is missing or not a string.</summary>
    private static string? Text(JsonObject payload, string name) =>
        payload[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private async Task<List<(long StepRunId, long TaskId, long ProjectId)>> ExhaustedStepsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT s.id, s.task_id, t.project_id FROM step_runs s JOIN tasks t ON t.id = s.task_id
            WHERE s.status = 'running' AND s.lease_until < clock_timestamp() AND s.attempt - s.limit_waits >= @max_attempts
            """);
        command.Parameters.AddWithValue("max_attempts", options.MaxAttempts);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<(long, long, long)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return result;
    }

    private async Task<List<long>> ProjectsAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetInt64(0));
        }

        return result;
    }
}
