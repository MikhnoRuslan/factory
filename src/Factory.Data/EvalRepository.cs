using Factory.Domain.Evals;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public enum EvalRunStatus
{
    Running,
    Done,
    Failed,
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
    string? Error = null);

/// <summary>Eval runs and their cases (T-027); one run at a time.</summary>
public sealed class EvalRepository(NpgsqlDataSource dataSource)
{
    public const string Channel = "evals";

    /// <summary>The session lock of the process that runs the running run.</summary>
    private const long RunLock = 0x4576616C52756EL;

    private const string CaseColumns =
        "id, run_id, case_id, category, expected, status, actual, task_id, hidden_tests_passed, old_tests_passed, gates_passed, must_not_change_kept, tokens, seconds, error";

    /// <summary>Starts a run with its cases pending; null when another run is still going.</summary>
    public async Task<long?> StartAsync(string datasetVersion, string config, IReadOnlyList<EvalCase> cases, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long runId;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO eval_runs (dataset_version, config) VALUES (@version, @config)
            ON CONFLICT ((true)) WHERE status = 'running' DO NOTHING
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

    /// <summary>The run that is going, if any.</summary>
    public async Task<(long Id, string DatasetVersion)?> RunningAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT id, dataset_version FROM eval_runs WHERE status = 'running'");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), reader.GetString(1)) : null;
    }

    /// <summary>The run's cases that are not finished: a case left running by a stopped factory goes on where it was.</summary>
    public async Task<IReadOnlyList<EvalCaseResult>> UnfinishedAsync(long runId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {CaseColumns} FROM eval_case_results WHERE run_id = @run AND status IN ('pending', 'running') ORDER BY case_id");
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

    /// <summary>The commit Publish PR pushed for the task; null when the route released no pull request.</summary>
    public async Task<string?> ReleasedCommitAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT result->>'commit' FROM step_runs WHERE task_id = @task AND kind = 'publish' AND status = 'succeeded' ORDER BY id DESC LIMIT 1");
        command.Parameters.AddWithValue("task", taskId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>The case runs as this task.</summary>
    public async Task StartCaseAsync(long caseResultId, long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE eval_case_results SET status = 'running', task_id = @task, started_at = now() WHERE id = @id");
        command.Parameters.AddWithValue("id", caseResultId);
        command.Parameters.AddWithValue("task", taskId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FinishCaseAsync(long caseResultId, EvalMeasurement measurement, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE eval_case_results
            SET status = @status, actual = @actual, hidden_tests_passed = @hidden, old_tests_passed = @old, gates_passed = @gates,
                must_not_change_kept = @kept, tokens = @tokens, seconds = @seconds, error = @error, finished_at = now()
            WHERE id = @id
            """);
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
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FinishRunAsync(long runId, string? error, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE eval_runs SET status = @status, error = @error, finished_at = now() WHERE id = @id AND status = 'running'");
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("status", error is null ? "done" : "failed");
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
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
    };
}
