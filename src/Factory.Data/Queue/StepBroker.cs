using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data.Queue;

public sealed record OrchestrationOptions
{
    /// <summary>How long a claimed step stays with its worker without a heartbeat (ADR-0001: 30–60 s).</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Executions a step gets before the task fails: a worker that died or reported an error counts as one. Retrying
    /// is normal after a crash (ADR-0001), endless retrying of a step that kills its worker is not.
    /// </summary>
    public int MaxAttempts { get; init; } = 3;
}

/// <summary>
/// A step leased to a worker. <see cref="Attempt"/> above 1 means an earlier execution died, failed or ran into a
/// subscription limit; then <see cref="StartCommit"/> is the commit the worktree must be reset to before the retry
/// (null if the first attempt died before recording it, or for a step that does not touch the worktree).
/// <see cref="LimitWaits"/> of the executions ran into a subscription limit and do not count toward the attempts.
/// </summary>
public sealed record ClaimedStep(
    long StepRunId,
    long TaskId,
    long ProjectId,
    StepRef Step,
    int Attempt,
    long ExecutionId,
    int ProfileVersion,
    int? Round,
    int? Fix,
    string? StartCommit = null,
    int LimitWaits = 0);

/// <summary>
/// The worker side of the step queue (ADR-0001, PoC-3): claim a step with <c>FOR UPDATE SKIP LOCKED</c>, keep its
/// lease with heartbeats, and finish it. Finishing is allowed only to the lease owner, and the step's result and the
/// task's transition are written in one transaction, so a crash leaves either the old state or the new one, and a
/// late result of a worker that lost its lease is discarded.
/// </summary>
public sealed class StepBroker(NpgsqlDataSource dataSource, ProfileCache profiles, OrchestrationOptions options)
{
    /// <summary>Executions a step gets before the task fails (<see cref="OrchestrationOptions.MaxAttempts"/>).</summary>
    public int MaxAttempts => options.MaxAttempts;

    /// <summary>Whether a failure of this execution fails the task: executions stopped by a subscription limit do not count.</summary>
    public bool IsLastAttempt(ClaimedStep claim) => claim.Attempt - claim.LimitWaits >= options.MaxAttempts;

    /// <summary>
    /// Leases the oldest step of the given executors that is queued or whose lease expired (its worker died), or
    /// returns null when there is none. A step that already used all attempts is left to the engine's sweep.
    /// </summary>
    public Task<ClaimedStep?> ClaimAsync(string worker, IReadOnlyCollection<Executor> executors, CancellationToken cancellationToken = default) =>
        ClaimAsync(worker, executors, null, cancellationToken);

    /// <summary>
    /// Same, limited to some step kinds: one executor serves several workers (the acceptance gates and publishing are
    /// both tools).
    /// </summary>
    public async Task<ClaimedStep?> ClaimAsync(string worker, IReadOnlyCollection<Executor> executors, IReadOnlyCollection<StepKind>? kinds, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worker);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long runId, taskId, projectId;
        await using (var candidate = new NpgsqlCommand(
            """
            SELECT s.id, s.task_id, t.project_id
            FROM step_runs s JOIN tasks t ON t.id = s.task_id
            WHERE s.executor = ANY(@executors)
              AND (@kinds::text[] IS NULL OR s.kind = ANY(@kinds))
              AND (s.status = 'queued' OR (s.status = 'running' AND s.lease_until < clock_timestamp() AND s.attempt - s.limit_waits < @max_attempts))
              AND t.status = 'running'
            ORDER BY s.id
            FOR NO KEY UPDATE OF s SKIP LOCKED
            LIMIT 1
            """,
            connection,
            transaction))
        {
            candidate.Parameters.Add(new NpgsqlParameter("executors", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = executors.Select(DbValues.Executor.ToDb).ToArray(),
            });
            candidate.Parameters.Add(new NpgsqlParameter("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = kinds is null ? DBNull.Value : kinds.Select(DbValues.StepKind.ToDb).ToArray(),
            });
            candidate.Parameters.AddWithValue("max_attempts", options.MaxAttempts);
            await using var reader = await candidate.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            (runId, taskId, projectId) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }

        // A transition of this project holds its lock and may be waiting for this very step row (a cancel): never
        // wait here while holding the row. The worker polls again in a moment.
        if (!await Transitions.TryLockProjectAsync(connection, transaction, projectId, cancellationToken))
        {
            return null;
        }

        ClaimedStep claim;
        await using (var lease = new NpgsqlCommand(
            """
            UPDATE step_runs s
            SET status = 'running', attempt = s.attempt + 1, lease_owner = @worker,
                lease_until = clock_timestamp() + @lease, started_at = coalesce(s.started_at, clock_timestamp())
            FROM tasks t
            WHERE s.id = @id AND t.id = s.task_id
            RETURNING s.kind, s.name, s.attempt, t.profile_version, s.round, s.fix, s.start_commit, s.limit_waits
            """,
            connection,
            transaction))
        {
            lease.Parameters.AddWithValue("worker", worker);
            lease.Parameters.AddWithValue("lease", options.Lease);
            lease.Parameters.AddWithValue("id", runId);
            await using var reader = await lease.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var kind = DbValues.StepKind.FromDb(reader.GetString(0));
            var step = kind == StepKind.Custom ? StepRef.Custom(reader.GetString(1)) : StepRef.Builtin(kind);
            claim = new ClaimedStep(
                runId, taskId, projectId, step, reader.GetInt32(2), 0, reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt32(7));
        }

        await using (var execution = new NpgsqlCommand(
            """
            INSERT INTO step_executions (step_run_id, attempt, worker, heartbeat_at)
            VALUES (@run, @attempt, @worker, clock_timestamp())
            RETURNING id
            """,
            connection,
            transaction))
        {
            execution.Parameters.AddWithValue("run", runId);
            execution.Parameters.AddWithValue("attempt", claim.Attempt);
            execution.Parameters.AddWithValue("worker", worker);
            claim = claim with { ExecutionId = (long)(await execution.ExecuteScalarAsync(cancellationToken))! };
        }

        await Transitions.EventAsync(connection, transaction, taskId, claim.Attempt == 1 ? "step_claimed" : "step_reclaimed",
            EventActor.Worker, runId, new JsonObject { ["worker"] = worker, ["attempt"] = claim.Attempt }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return claim;
    }

    /// <summary>Extends the lease. False means the worker lost the step (lease expired and taken, or cancelled): stop working on it.</summary>
    public async Task<bool> HeartbeatAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH extended AS (
                UPDATE step_runs SET lease_until = clock_timestamp() + @lease
                WHERE id = @id AND lease_owner = @worker AND attempt = @attempt AND status = 'running'
                RETURNING id
            )
            UPDATE step_executions SET heartbeat_at = clock_timestamp()
            WHERE id = @execution AND EXISTS (SELECT 1 FROM extended)
            """);
        command.Parameters.AddWithValue("lease", options.Lease);
        command.Parameters.AddWithValue("id", claim.StepRunId);
        command.Parameters.AddWithValue("worker", worker);
        command.Parameters.AddWithValue("execution", claim.ExecutionId);
        command.Parameters.AddWithValue("attempt", claim.Attempt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Records the commit the worktree was on when the step first started, so a retry can be reset to it (ADR-0001).
    /// Only the first recording counts: a retry must not move the point it resets to. Returns false when the worker no
    /// longer owns the step.
    /// </summary>
    public async Task<bool> RecordStartCommitAsync(ClaimedStep claim, string worker, string commit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE step_runs SET start_commit = coalesce(start_commit, @commit)
            WHERE id = @id AND lease_owner = @worker AND attempt = @attempt AND status = 'running'
            """);
        command.Parameters.AddWithValue("commit", commit);
        command.Parameters.AddWithValue("id", claim.StepRunId);
        command.Parameters.AddWithValue("worker", worker);
        command.Parameters.AddWithValue("attempt", claim.Attempt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Records the step's verdict and result and moves the task along its route, in one transaction. Returns false
    /// when the worker no longer owns the step: the result is discarded.
    /// </summary>
    public Task<bool> CompleteAsync(
        ClaimedStep claim, string worker, StepVerdict verdict, string? resultJson = null, CancellationToken cancellationToken = default) =>
        CompleteAsync(claim, worker, verdict, resultJson, null, cancellationToken);

    /// <summary>
    /// Same, with more to write in the same transaction once the worker is confirmed as the step's owner (the
    /// acceptance report): it is stored exactly when the step's result is.
    /// </summary>
    public async Task<bool> CompleteAsync(
        ClaimedStep claim, string worker, StepVerdict verdict, string? resultJson,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? alongside, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Transitions.LockProjectAsync(connection, transaction, claim.ProjectId, cancellationToken);

        await using (var finish = new NpgsqlCommand(
            """
            UPDATE step_runs
            SET status = 'succeeded', verdict = @verdict, result = @result, finished_at = clock_timestamp(),
                lease_owner = NULL, lease_until = NULL
            WHERE id = @id AND lease_owner = @worker AND attempt = @attempt AND status = 'running'
            """,
            connection,
            transaction))
        {
            finish.Parameters.AddWithValue("verdict", Verdicts.ToDb(verdict));
            finish.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Jsonb) { Value = (object?)resultJson ?? DBNull.Value });
            finish.Parameters.AddWithValue("id", claim.StepRunId);
            finish.Parameters.AddWithValue("worker", worker);
            finish.Parameters.AddWithValue("attempt", claim.Attempt);
            if (await finish.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                await MarkExecutionAsync(connection, null, claim.ExecutionId, "lost_lease", cancellationToken);
                return false;
            }
        }

        if (alongside is not null)
        {
            await alongside(connection, transaction, cancellationToken);
        }

        var task = await Transitions.LockTaskAsync(connection, transaction, claim.TaskId, cancellationToken);
        await Transitions.EventAsync(connection, transaction, task.Id, "step_completed", EventActor.Worker, claim.StepRunId,
            new JsonObject { ["step"] = claim.Step.ToKey(), ["verdict"] = Verdicts.ToDb(verdict) }, cancellationToken);

        var profile = await profiles.GetAsync(connection, transaction, task.ProjectId, claim.ProfileVersion, cancellationToken);
        var state = new RouteState(task.Source, task.CriticRound, task.FixCount, task.InFix, task.Replanned, task.RiskLevel);
        var decision = WithAgentReason(profile.Pipeline.Decide(claim.Step, verdict, state), resultJson);
        await Transitions.ApplyAsync(connection, transaction, task, decision, profile,
            new StepOutcome(claim.Step, claim.StepRunId, resultJson), EventActor.Orchestrator, cancellationToken);

        await MarkExecutionAsync(connection, transaction, claim.ExecutionId, "committed", cancellationToken);
        await Transitions.AdmitAsync(connection, transaction, task.ProjectId, profiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The step could not be executed (the CLI crashed, a timeout, an infrastructure error). The step goes back to
    /// the queue, or fails the task after <see cref="OrchestrationOptions.MaxAttempts"/>. A failure that a retry cannot
    /// fix (<paramref name="stop"/>, e.g. <see cref="StopCode.BranchConflict"/>) stops the task at once with that code.
    /// Returns false when the worker no longer owns the step.
    /// </summary>
    public async Task<bool> FailAsync(ClaimedStep claim, string worker, string error, CancellationToken cancellationToken = default) =>
        await FailAsync(claim, worker, error, null, cancellationToken);

    /// <inheritdoc cref="FailAsync(ClaimedStep, string, string, CancellationToken)"/>
    public async Task<bool> FailAsync(ClaimedStep claim, string worker, string error, StopCode? stop, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Transitions.LockProjectAsync(connection, transaction, claim.ProjectId, cancellationToken);

        var exhausted = stop is not null || IsLastAttempt(claim);
        await using (var release = new NpgsqlCommand(
            """
            UPDATE step_runs
            SET status = CASE WHEN @exhausted THEN 'failed' ELSE 'queued' END,
                error = @error, lease_owner = NULL, lease_until = NULL,
                finished_at = CASE WHEN @exhausted THEN clock_timestamp() END
            WHERE id = @id AND lease_owner = @worker AND attempt = @attempt AND status = 'running'
            """,
            connection,
            transaction))
        {
            release.Parameters.AddWithValue("exhausted", exhausted);
            release.Parameters.AddWithValue("error", error);
            release.Parameters.AddWithValue("id", claim.StepRunId);
            release.Parameters.AddWithValue("worker", worker);
            release.Parameters.AddWithValue("attempt", claim.Attempt);
            if (await release.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                await MarkExecutionAsync(connection, null, claim.ExecutionId, "lost_lease", cancellationToken);
                return false;
            }
        }

        await MarkExecutionAsync(connection, transaction, claim.ExecutionId, "failed", cancellationToken);
        var task = await Transitions.LockTaskAsync(connection, transaction, claim.TaskId, cancellationToken);
        await Transitions.EventAsync(connection, transaction, task.Id, exhausted ? "step_failed" : "step_retry", EventActor.Worker,
            claim.StepRunId, new JsonObject { ["attempt"] = claim.Attempt, ["error"] = error }, cancellationToken);
        if (exhausted)
        {
            var reason = stop is { } code
                ? new StopReason(code, $"{claim.Step.ToKey()}: {error}")
                : new StopReason(StopCode.StepFailed, $"{claim.Step.ToKey()} failed {claim.Attempt - claim.LimitWaits} times: {error}");
            await Transitions.FinishAsync(connection, transaction, task, FactoryTaskStatus.Stopped, reason, EventActor.Orchestrator, cancellationToken);
            await Transitions.AdmitAsync(connection, transaction, task.ProjectId, profiles, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The agent ran into its subscription limit (T-028): the step goes back to the queue without using up an attempt,
    /// and the worker claims no new steps of that provider until the window resets. Returns false when the worker no
    /// longer owns the step.
    /// </summary>
    public async Task<bool> DeferAsync(ClaimedStep claim, string worker, string reason, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Transitions.LockProjectAsync(connection, transaction, claim.ProjectId, cancellationToken);

        await using (var release = new NpgsqlCommand(
            """
            UPDATE step_runs
            SET status = 'queued', limit_waits = limit_waits + 1, error = @error, lease_owner = NULL, lease_until = NULL
            WHERE id = @id AND lease_owner = @worker AND attempt = @attempt AND status = 'running'
            """,
            connection,
            transaction))
        {
            release.Parameters.AddWithValue("error", reason);
            release.Parameters.AddWithValue("id", claim.StepRunId);
            release.Parameters.AddWithValue("worker", worker);
            release.Parameters.AddWithValue("attempt", claim.Attempt);
            if (await release.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                await MarkExecutionAsync(connection, null, claim.ExecutionId, "lost_lease", cancellationToken);
                return false;
            }
        }

        await MarkExecutionAsync(connection, transaction, claim.ExecutionId, "rate_limited", cancellationToken);
        await Transitions.LockTaskAsync(connection, transaction, claim.TaskId, cancellationToken);
        await Transitions.EventAsync(connection, transaction, claim.TaskId, "step_waits_for_limit", EventActor.Worker, claim.StepRunId,
            new JsonObject { ["attempt"] = claim.Attempt, ["reason"] = reason }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// A stop the agent asked for (Refinement or Planning refused the task, Implement needs a human, T-037) carries the agent's
    /// reason in its message: the human reads why on the STOP screen.
    /// </summary>
    public static Decision WithAgentReason(Decision decision, string? resultJson)
    {
        var field = decision switch
        {
            Decision.Stopped { Reason.Code: StopCode.TaskBlocked } => "blocked",
            Decision.Stopped { Reason.Code: StopCode.NeedsHuman } => "needs_human",
            _ => null,
        };
        if (field is null || resultJson is null || decision is not Decision.Stopped stopped)
        {
            return decision;
        }

        var reason = JsonNode.Parse(resultJson)?[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;
        return string.IsNullOrEmpty(reason)
            ? decision
            : stopped with { Reason = stopped.Reason with { Message = $"{stopped.Reason.Message}: {reason}" } };
    }

    private static async Task MarkExecutionAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long executionId, string outcome, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE step_executions SET outcome = @outcome, finished_at = clock_timestamp() WHERE id = @id AND finished_at IS NULL",
            connection,
            transaction);
        command.Parameters.AddWithValue("outcome", outcome);
        command.Parameters.AddWithValue("id", executionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Step verdicts as stored in step_runs.verdict.</summary>
public static class Verdicts
{
    public static string ToDb(StepVerdict verdict) =>
        System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(verdict.ToString());
}
