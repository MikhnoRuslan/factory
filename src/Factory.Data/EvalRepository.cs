using Factory.Domain.Evals;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public enum EvalRunStatus
{
    Running,

    /// <summary>A person paused it: no case goes on until it is resumed; it still holds the place of a new run.</summary>
    Paused,
    Done,
    Failed,

    /// <summary>A person stopped it; like a failed run, never a baseline.</summary>
    Cancelled,
}

public enum EvalCaseStatus
{
    Pending,
    Running,
    Done,
    Error,
}

/// <summary>How a case of a run ended (ADR-0016): the outcome against the expected one and what was measured after release.</summary>
public sealed record EvalCaseResult
{
    public required long Id { get; init; }

    public required long RunId { get; init; }

    public required string CaseId { get; init; }

    public required EvalCategory Category { get; init; }

    public required EvalOutcome Expected { get; init; }

    public required EvalCaseStatus Status { get; init; }

    /// <summary>Null until the case ended; <see cref="EvalActual.Error"/> when it could not be run or measured.</summary>
    public EvalActual? Actual { get; init; }

    public long? TaskId { get; init; }

    public bool? HiddenTestsPassed { get; init; }

    public bool? OldTestsPassed { get; init; }

    public bool? GatesPassed { get; init; }

    public bool? MustNotChangeKept { get; init; }

    public long Tokens { get; init; }

    public int Seconds { get; init; }

    public string? Error { get; init; }

    /// <summary>What the measurement saw, as the harness wrote it (JSON); null when there was nothing to say.</summary>
    public string? DetailsJson { get; init; }

    /// <summary>How long the run stood paused while the case's task had not ended: not the case's time.</summary>
    public int PausedSeconds { get; init; }

    /// <summary>Which try of the case this is: 1, and one more for each rerun.</summary>
    public int Attempt { get; init; } = 1;
}

public enum EvalRerunOutcome
{
    /// <summary>The case is in line: in its going run, or in its finished run reopened for it.</summary>
    Queued,
    UnknownRun,
    UnknownCase,

    /// <summary>The case is the one its going run is on: it cannot start again while it runs.</summary>
    CaseRunning,

    /// <summary>The run has ended and another one is going: one run at a time.</summary>
    AnotherRunGoing,
}

public sealed record EvalRun(
    long Id,
    string DatasetVersion,
    EvalRunStatus Status,
    string Config,
    string? Error,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    IReadOnlyList<EvalCaseResult> Cases);

/// <summary>What the harness measured for a case once it ended.</summary>
public sealed record EvalMeasurement(
    EvalActual Actual,
    bool? HiddenTestsPassed,
    bool? OldTestsPassed,
    bool? GatesPassed,
    bool? MustNotChangeKept,
    long Tokens,
    int Seconds,
    string? Error = null,
    string? DetailsJson = null);

/// <summary>Eval runs and their cases (T-027); one run at a time.</summary>
public sealed class EvalRepository(NpgsqlDataSource dataSource)
{
    public const string Channel = "evals";

    /// <summary>The session lock of the process that runs the running run.</summary>
    private const long RunLock = 0x4576616C52756EL;

    private const string CaseColumns =
        "id, run_id, case_id, category, expected, status, actual, task_id, hidden_tests_passed, old_tests_passed, gates_passed, must_not_change_kept, tokens, seconds, error, details, paused_seconds, attempt";

    /// <summary>Starts a run with its cases pending; null when another run is still going.</summary>
    public async Task<long?> StartAsync(string datasetVersion, string config, IReadOnlyList<EvalCase> cases, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long runId;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO eval_runs (dataset_version, config) VALUES (@version, @config)
            ON CONFLICT ((true)) WHERE status IN ('running', 'paused') DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("version", datasetVersion);
            insert.Parameters.AddWithValue("config", config);
            if (await insert.ExecuteScalarAsync(cancellationToken) is not long id)
            {
                return null;
            }

            runId = id;
        }

        await using (var add = new NpgsqlCommand(
            """
            INSERT INTO eval_case_results (run_id, case_id, category, expected)
            SELECT @run, * FROM unnest(@ids, @categories, @expected)
            """, connection, transaction))
        {
            add.Parameters.AddWithValue("run", runId);
            add.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cases.Select(c => c.Id).ToArray() });
            add.Parameters.Add(new NpgsqlParameter("categories", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cases.Select(c => DbValues.EvalCategory.ToDb(c.Category)).ToArray() });
            add.Parameters.Add(new NpgsqlParameter("expected", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cases.Select(c => DbValues.EvalOutcome.ToDb(c.ExpectedOutcome)).ToArray() });
            await add.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return runId;
    }

    /// <summary>The newest runs first, with their cases in dataset order.</summary>
    public async Task<IReadOnlyList<EvalRun>> ListAsync(int limit, CancellationToken cancellationToken = default)
    {
        var runs = new List<EvalRun>();
        await using (var command = dataSource.CreateCommand(
            "SELECT id, dataset_version, status, config, error, started_at, finished_at FROM eval_runs ORDER BY id DESC LIMIT @limit"))
        {
            command.Parameters.AddWithValue("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                runs.Add(new EvalRun(
                    reader.GetInt64(0), reader.GetString(1), DbValues.EvalRunStatus.FromDb(reader.GetString(2)), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6), []));
            }
        }

        if (runs.Count == 0)
        {
            return runs;
        }

        await using var cases = dataSource.CreateCommand($"SELECT {CaseColumns} FROM eval_case_results WHERE run_id = ANY(@runs) ORDER BY case_id");
        cases.Parameters.AddWithValue("runs", runs.Select(r => r.Id).ToArray());
        var byRun = new Dictionary<long, List<EvalCaseResult>>();
        await using (var reader = await cases.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var result = ReadCase(reader);
                (byRun.TryGetValue(result.RunId, out var list) ? list : byRun[result.RunId] = []).Add(result);
            }
        }

        return [.. runs.Select(r => r with { Cases = byRun.GetValueOrDefault(r.Id) ?? [] })];
    }

    /// <summary>A case of a run; null when the run has no such case.</summary>
    public async Task<EvalCaseResult?> GetCaseAsync(long runId, string caseId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {CaseColumns} FROM eval_case_results WHERE run_id = @run AND case_id = @case");
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("case", caseId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCase(reader) : null;
    }

    /// <summary>The run that is going, if any.</summary>
    public async Task<(long Id, string DatasetVersion)?> RunningAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT id, dataset_version FROM eval_runs WHERE status = 'running'");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), reader.GetString(1)) : null;
    }

    /// <summary>The run's status; null when there is no such run.</summary>
    public async Task<EvalRunStatus?> StatusAsync(long runId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT status FROM eval_runs WHERE id = @id");
        command.Parameters.AddWithValue("id", runId);
        return await command.ExecuteScalarAsync(cancellationToken) is string status ? DbValues.EvalRunStatus.FromDb(status) : null;
    }

    public async Task<bool> IsRunningAsync(long runId, CancellationToken cancellationToken = default) =>
        await StatusAsync(runId, cancellationToken) == EvalRunStatus.Running;

    /// <summary>
    /// Stops a running or paused run and, in the same transaction, asks for the cancel of the tasks its cases are on: a
    /// factory stopped right after never leaves such a task going. The unfinished cases stay as they were and are not
    /// shown; a run reopened for a rerun gets its old status back. False when the run is neither running nor paused.
    /// </summary>
    public async Task<bool> CancelAsync(long runId, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var stop = new NpgsqlCommand(
            """
            UPDATE eval_runs SET status = COALESCE(reopened_from, 'cancelled'), finished_at = now(), only_cases = NULL, reopened_from = NULL
            WHERE id = @id AND status IN ('running', 'paused')
            """, connection, transaction))
        {
            stop.Parameters.AddWithValue("id", runId);
            if (await stop.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        // A new statement sees a case that started its task just before the run's row was taken (StartCaseAsync).
        await using (var cancel = new NpgsqlCommand(
            """
            INSERT INTO human_actions (task_id, kind, actor)
            SELECT t.id, @kind, @actor FROM tasks t
            WHERE t.id IN (SELECT task_id FROM eval_case_results WHERE run_id = @id AND status = 'running' AND task_id IS NOT NULL)
            FOR NO KEY UPDATE OF t
            """, connection, transaction))
        {
            cancel.Parameters.AddWithValue("id", runId);
            cancel.Parameters.AddWithValue("kind", DbValues.HumanActionKind.ToDb(Domain.HumanActionKind.Cancel));
            cancel.Parameters.AddWithValue("actor", actor);
            await cancel.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Pauses a running run and, in the same transaction, asks for the pause of the tasks its cases are on: a queued task
    /// waits, a running one stops after the step it is on; one waiting for the human simulator just waits. False when the
    /// run is not running.
    /// </summary>
    public async Task<bool> PauseAsync(long runId, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var change = new NpgsqlCommand(
            "UPDATE eval_runs SET status = 'paused', paused_at = now() WHERE id = @id AND status = 'running'", connection, transaction))
        {
            change.Parameters.AddWithValue("id", runId);
            if (await change.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        // The run's row is taken, so a case that starts its task now waits and then sees the pause (StartCaseAsync), and
        // the worker's guarded actions (AddIfRunningAsync) either went in before this pause, which then applies after
        // them, or see the run paused. Every unfinished task gets one: the factory refuses it where there is nothing to
        // pause (a task waiting for the simulator), and applies it after a resume or an answer still pending.
        await using (var pause = new NpgsqlCommand(
            """
            INSERT INTO human_actions (task_id, kind, actor)
            SELECT t.id, @kind, @actor FROM tasks t
            WHERE t.id IN (SELECT task_id FROM eval_case_results WHERE run_id = @id AND status = 'running' AND task_id IS NOT NULL)
              AND t.status NOT IN ('done', 'stopped', 'cancelled')
            FOR NO KEY UPDATE OF t
            """, connection, transaction))
        {
            pause.Parameters.AddWithValue("id", runId);
            pause.Parameters.AddWithValue("kind", DbValues.HumanActionKind.ToDb(Domain.HumanActionKind.Pause));
            pause.Parameters.AddWithValue("actor", actor);
            await pause.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Resumes a paused run; the worker then goes on with the case where it was and resumes its task (it brings the
    /// task in line with the run, so a pause still pending on the task is undone too). False when the run is not paused.
    /// </summary>
    public async Task<bool> ResumeAsync(long runId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH resumed AS (
                UPDATE eval_runs r SET status = 'running', paused_at = NULL
                FROM (SELECT id, paused_at FROM eval_runs WHERE id = @id AND status = 'paused' FOR UPDATE) old
                WHERE r.id = old.id
                RETURNING old.paused_at),
            cases AS (
                UPDATE eval_case_results c
                SET paused_seconds = c.paused_seconds + GREATEST(0, extract(epoch FROM now() - resumed.paused_at))::int,
                    alive_at = now()
                FROM resumed, tasks t
                WHERE c.run_id = @id AND c.status = 'running' AND t.id = c.task_id AND t.finished_at IS NULL AND resumed.paused_at IS NOT NULL)
            SELECT count(*) FROM resumed
            """);
        command.Parameters.AddWithValue("id", runId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))! > 0;
    }

    /// <summary>
    /// Records a human action for a case's task only while the run is running, under its row: a pause committed just
    /// before is seen (null then, nothing recorded), and one committed after applies after this action.
    /// </summary>
    public async Task<long?> AddIfRunningAsync(long runId, long taskId, Domain.HumanActionKind kind, string? payloadJson, string actor, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH run AS (SELECT id FROM eval_runs WHERE id = @run AND status = 'running' FOR SHARE)
            INSERT INTO human_actions (task_id, kind, payload, actor)
            SELECT @task, @kind, @payload, @actor FROM run
            RETURNING id
            """);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("task", taskId);
        command.Parameters.AddWithValue("kind", DbValues.HumanActionKind.ToDb(kind));
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = (object?)payloadJson ?? DBNull.Value });
        command.Parameters.AddWithValue("actor", actor);
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    /// <summary>
    /// The run's cases that are not finished, in the order they go: a case left running by a stopped factory first, where
    /// it was, then the rest in dataset order. A run reopened for a rerun takes only the cases it was reopened for.
    /// </summary>
    public async Task<IReadOnlyList<EvalCaseResult>> UnfinishedAsync(long runId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {CaseColumns} FROM eval_case_results
            WHERE run_id = @run AND status IN ('pending', 'running')
              AND (SELECT r.only_cases IS NULL OR case_id = ANY (r.only_cases) FROM eval_runs r WHERE r.id = @run)
            ORDER BY status = 'running' DESC, case_id
            """);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<EvalCaseResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadCase(reader));
        }

        return result;
    }

    /// <summary>
    /// Holds the run for this process until disposed (a session advisory lock): factories sharing one database never
    /// run the same cases twice. Null when another process holds it.
    /// </summary>
    public async Task<IAsyncDisposable?> TryLockAsync(CancellationToken cancellationToken = default)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.AddWithValue("key", RunLock);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
            {
                return new HeldLock(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    /// <summary>The project made for a case of the run, by its name, and its task if one was created.</summary>
    public async Task<(long ProjectId, long? TaskId)?> CaseProjectAsync(long runId, string projectName, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT p.id, (SELECT max(t.id) FROM tasks t WHERE t.project_id = p.id) FROM projects p WHERE p.eval_run_id = @run AND p.name = @name");
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("name", projectName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)) : null;
    }

    /// <summary>The outcome a running case reached before its task is cancelled; the case stays running until measured.</summary>
    public async Task NoteOutcomeAsync(long caseResultId, EvalActual actual, string? error, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE eval_case_results SET actual = @actual, error = @error WHERE id = @id AND status = 'running'");
        command.Parameters.AddWithValue("id", caseResultId);
        command.Parameters.AddWithValue("actual", DbValues.EvalActual.ToDb(actual));
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Marks a running case as seen by the harness now (T-037) and, in the same transaction, adds to its paused seconds
    /// the downtime <paramref name="downtime"/> finds between the previous mark (null on the first) and now. Returns the
    /// downtime added and the case's paused seconds; null when the case is not running.
    /// </summary>
    public async Task<(TimeSpan Downtime, int PausedSeconds)?> MarkCaseAliveAsync(
        long caseResultId, Func<DateTimeOffset?, DateTimeOffset, TimeSpan> downtime, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        DateTimeOffset? previous;
        DateTimeOffset now;
        await using (var read = new NpgsqlCommand(
            "SELECT alive_at, now() FROM eval_case_results WHERE id = @id AND status = 'running' FOR UPDATE", connection, transaction))
        {
            read.Parameters.AddWithValue("id", caseResultId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            previous = reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0);
            now = reader.GetFieldValue<DateTimeOffset>(1);
        }

        var seconds = (int)Math.Max(0, downtime(previous, now).TotalSeconds);
        await using var update = new NpgsqlCommand(
            "UPDATE eval_case_results SET alive_at = now(), paused_seconds = paused_seconds + @seconds WHERE id = @id RETURNING paused_seconds",
            connection, transaction);
        update.Parameters.AddWithValue("id", caseResultId);
        update.Parameters.AddWithValue("seconds", seconds);
        var total = (int)(await update.ExecuteScalarAsync(cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);
        return (TimeSpan.FromSeconds(seconds), total);
    }

    /// <summary>The commit Publish PR pushed for the task; null when the route released no pull request.</summary>
    public async Task<string?> ReleasedCommitAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT result->>'commit' FROM step_runs WHERE task_id = @task AND kind = 'publish' AND status = 'succeeded' ORDER BY id DESC LIMIT 1");
        command.Parameters.AddWithValue("task", taskId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// The case runs as this task; returns the run's status. The task is recorded while the run is running or paused (a
    /// stop then cancels it, a resume finds it); the caller pauses it when paused, and cancels it otherwise.
    /// </summary>
    public async Task<EvalRunStatus?> StartCaseAsync(long caseResultId, long taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var status = await RunStatusAsync(connection, transaction, caseResultId, cancellationToken);
        if (status is not (EvalRunStatus.Running or EvalRunStatus.Paused))
        {
            return status;
        }

        await using var command = new NpgsqlCommand(
            "UPDATE eval_case_results SET status = 'running', task_id = @task, started_at = now() WHERE id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", caseResultId);
        command.Parameters.AddWithValue("task", taskId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return status;
    }

    /// <summary>Records how the case ended; false, and nothing recorded, when the run was stopped meanwhile.</summary>
    public async Task<bool> FinishCaseAsync(long caseResultId, EvalMeasurement measurement, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await RunIsGoingAsync(connection, transaction, caseResultId, cancellationToken))
        {
            return false;
        }

        await using var command = new NpgsqlCommand(
            """
            UPDATE eval_case_results
            SET status = @status, actual = @actual, hidden_tests_passed = @hidden, old_tests_passed = @old, gates_passed = @gates,
                must_not_change_kept = @kept, tokens = @tokens, seconds = @seconds, error = @error, details = @details,
                finished_at = now()
            WHERE id = @id
            """, connection, transaction);
        command.Parameters.AddWithValue("id", caseResultId);
        command.Parameters.AddWithValue("status", measurement.Actual == EvalActual.Error ? "error" : "done");
        command.Parameters.AddWithValue("actual", DbValues.EvalActual.ToDb(measurement.Actual));
        command.Parameters.Add(Flag("hidden", measurement.HiddenTestsPassed));
        command.Parameters.Add(Flag("old", measurement.OldTestsPassed));
        command.Parameters.Add(Flag("gates", measurement.GatesPassed));
        command.Parameters.Add(Flag("kept", measurement.MustNotChangeKept));
        command.Parameters.AddWithValue("tokens", measurement.Tokens);
        command.Parameters.AddWithValue("seconds", measurement.Seconds);
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)measurement.Error ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("details", NpgsqlDbType.Jsonb) { Value = (object?)measurement.DetailsJson ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Whether the case's run is still running, holding its row until the transaction ends: a stop waits for a case
    /// being started or finished, and a case waits for a stop, then sees it.
    /// </summary>
    private static async Task<bool> RunIsGoingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long caseResultId, CancellationToken cancellationToken) =>
        await RunStatusAsync(connection, transaction, caseResultId, cancellationToken) == EvalRunStatus.Running;

    private static async Task<EvalRunStatus?> RunStatusAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long caseResultId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {CaseRunStatus} FROM eval_runs r JOIN eval_case_results c ON c.run_id = r.id WHERE c.id = @id FOR SHARE OF r", connection, transaction);
        command.Parameters.AddWithValue("id", caseResultId);
        return await command.ExecuteScalarAsync(cancellationToken) is string status ? DbValues.EvalRunStatus.FromDb(status) : null;
    }

    /// <summary>
    /// The run's status as a case sees it: a run reopened for other cases is not going for this one (a case a stop cut
    /// short, still on the worker when a rerun reopened the run, must not go on).
    /// </summary>
    private const string CaseRunStatus = "CASE WHEN r.only_cases IS NULL OR c.case_id = ANY (r.only_cases) THEN r.status ELSE 'cancelled' END";

    /// <summary>The status of the case's run as the case sees it (see <see cref="CaseRunStatus"/>); null when there is no such case.</summary>
    public async Task<EvalRunStatus?> CaseStatusAsync(long caseResultId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {CaseRunStatus} FROM eval_runs r JOIN eval_case_results c ON c.run_id = r.id WHERE c.id = @id");
        command.Parameters.AddWithValue("id", caseResultId);
        return await command.ExecuteScalarAsync(cancellationToken) is string status ? DbValues.EvalRunStatus.FromDb(status) : null;
    }

    /// <summary>
    /// Ends the running run: done, or failed with <paramref name="error"/>. A run reopened for a rerun gets the status it
    /// had back (and a failed one its error), unless it failed now. A run with a case it takes still in line (a rerun
    /// that came in after the worker last looked) is not done: false, and the worker goes on with that case.
    /// </summary>
    public async Task<bool> FinishRunAsync(long runId, string? error, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE eval_runs
            SET status = CASE WHEN @error IS NULL THEN COALESCE(reopened_from, 'done') ELSE 'failed' END,
                error = COALESCE(@error, CASE WHEN reopened_from = 'failed' THEN error END),
                finished_at = now(), only_cases = NULL, reopened_from = NULL
            WHERE id = @id AND status = 'running'
              AND (@error IS NOT NULL OR NOT EXISTS (
                  SELECT 1 FROM eval_case_results c
                  WHERE c.run_id = @id AND c.status IN ('pending', 'running') AND (only_cases IS NULL OR c.case_id = ANY (only_cases))))
            """);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>
    /// Puts one case of the run back in line, as a new attempt with nothing measured yet. In a running or paused run the
    /// case goes when its turn comes (one going on now is refused); a finished run is reopened as running for that case
    /// alone, and gets its status back once the case ended. The case's old task and project stay as they were.
    /// </summary>
    public async Task<EvalRerunOutcome> RerunCaseAsync(long runId, string caseId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        EvalRunStatus status;
        await using (var run = new NpgsqlCommand("SELECT status FROM eval_runs WHERE id = @id FOR UPDATE", connection, transaction))
        {
            run.Parameters.AddWithValue("id", runId);
            if (await run.ExecuteScalarAsync(cancellationToken) is not string found)
            {
                return EvalRerunOutcome.UnknownRun;
            }

            status = DbValues.EvalRunStatus.FromDb(found);
        }

        EvalCaseStatus caseStatus;
        await using (var row = new NpgsqlCommand(
            "SELECT status FROM eval_case_results WHERE run_id = @run AND case_id = @case FOR UPDATE", connection, transaction))
        {
            row.Parameters.AddWithValue("run", runId);
            row.Parameters.AddWithValue("case", caseId);
            if (await row.ExecuteScalarAsync(cancellationToken) is not string found)
            {
                return EvalRerunOutcome.UnknownCase;
            }

            caseStatus = DbValues.EvalCaseStatus.FromDb(found);
        }

        var going = status is EvalRunStatus.Running or EvalRunStatus.Paused;
        if (going && caseStatus == EvalCaseStatus.Running)
        {
            return EvalRerunOutcome.CaseRunning;
        }

        if (!going)
        {
            await using var busy = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM eval_runs WHERE status IN ('running', 'paused'))", connection, transaction);
            if (await busy.ExecuteScalarAsync(cancellationToken) is true)
            {
                return EvalRerunOutcome.AnotherRunGoing;
            }
        }

        // A case still pending in a going run has not been tried yet: it only joins the cases a reopened run takes.
        // Anything else starts afresh, so a case a stopped run left halfway never picks up its old task.
        // A finished run also puts back the case a stop left halfway (its task cancelled): it is not going on, and a
        // later rerun of it starts afresh too.
        if (!going || caseStatus != EvalCaseStatus.Pending)
        {
            await using var reset = new NpgsqlCommand(
                """
                UPDATE eval_case_results
                SET status = 'pending', actual = NULL, task_id = NULL, hidden_tests_passed = NULL, old_tests_passed = NULL,
                    gates_passed = NULL, must_not_change_kept = NULL, tokens = 0, seconds = 0, error = NULL, details = NULL,
                    started_at = NULL, finished_at = NULL, paused_seconds = 0, alive_at = NULL, attempt = attempt + 1
                WHERE run_id = @run AND (case_id = @case OR (@reopen AND status = 'running'))
                """, connection, transaction);
            reset.Parameters.AddWithValue("run", runId);
            reset.Parameters.AddWithValue("case", caseId);
            reset.Parameters.AddWithValue("reopen", !going);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var reopen = new NpgsqlCommand(
            going
                ? "UPDATE eval_runs SET only_cases = array_append(only_cases, @case) WHERE id = @id AND only_cases IS NOT NULL AND NOT @case = ANY (only_cases)"
                : """
                  UPDATE eval_runs SET status = 'running', reopened_from = status, only_cases = ARRAY[@case], finished_at = NULL, paused_at = NULL
                  WHERE id = @id
                  """, connection, transaction))
        {
            reopen.Parameters.AddWithValue("id", runId);
            reopen.Parameters.AddWithValue("case", caseId);
            try
            {
                await reopen.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // Another run started between the check and the reopen.
                return EvalRerunOutcome.AnotherRunGoing;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return EvalRerunOutcome.Queued;
    }

    /// <summary>All tokens the task spent: its steps and the sessions around them.</summary>
    public async Task<long> TokensAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT COALESCE(sum(input_tokens + cache_read_tokens + cache_write_tokens + output_tokens), 0)::bigint FROM token_usage WHERE task_id = @task");
        command.Parameters.AddWithValue("task", taskId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private sealed class HeldLock(NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                command.Parameters.AddWithValue("key", RunLock);
                await command.ExecuteScalarAsync();
            }
            catch (NpgsqlException)
            {
                // A broken connection ended the session, and the lock with it.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }

    private static NpgsqlParameter Flag(string name, bool? value) =>
        new(name, NpgsqlDbType.Boolean) { Value = (object?)value ?? DBNull.Value };

    private static EvalCaseResult ReadCase(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        RunId = reader.GetInt64(1),
        CaseId = reader.GetString(2),
        Category = DbValues.EvalCategory.FromDb(reader.GetString(3)),
        Expected = DbValues.EvalOutcome.FromDb(reader.GetString(4)),
        Status = DbValues.EvalCaseStatus.FromDb(reader.GetString(5)),
        Actual = reader.IsDBNull(6) ? null : DbValues.EvalActual.FromDb(reader.GetString(6)),
        TaskId = reader.IsDBNull(7) ? null : reader.GetInt64(7),
        HiddenTestsPassed = reader.IsDBNull(8) ? null : reader.GetBoolean(8),
        OldTestsPassed = reader.IsDBNull(9) ? null : reader.GetBoolean(9),
        GatesPassed = reader.IsDBNull(10) ? null : reader.GetBoolean(10),
        MustNotChangeKept = reader.IsDBNull(11) ? null : reader.GetBoolean(11),
        Tokens = reader.GetInt64(12),
        Seconds = reader.GetInt32(13),
        Error = reader.IsDBNull(14) ? null : reader.GetString(14),
        DetailsJson = reader.IsDBNull(15) ? null : reader.GetString(15),
        PausedSeconds = reader.GetInt32(16),
        Attempt = reader.GetInt32(17),
    };
}
