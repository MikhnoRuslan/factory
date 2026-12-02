using Factory.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

public enum AgentLogKind
{
    Tool,
    Message,
    Result,
    Error,
}

/// <summary>A condensed line of an agent's output for the UI (ADR-0002: the full stream is a file).</summary>
public sealed record AgentLogLine(DateTimeOffset At, AgentLogKind Kind, string Text);

public sealed record AgentLogEntry(long Id, long TaskId, long StepRunId, DateTimeOffset At, AgentLogKind Kind, string Text);

/// <summary>Token counters of one execution, as the CLI reports them; all four matter for the limits (PoC-1).</summary>
public sealed record TokenUsageRecord(
    string Provider, string Model, long Input, long CacheRead, long CacheWrite, long Output, decimal? CostUsd);

/// <summary>
/// A subscription limit reading: <paramref name="UsedPercent"/> of the window, 0–100 and beyond; <paramref name="Status"/>
/// is a <see cref="DbValues.LimitStatus"/> value. <paramref name="At"/> is set on the way out of the database.
/// </summary>
public sealed record RateLimitReading(string Provider, string Window, decimal UsedPercent, string Status, DateTimeOffset? ResetsAt, DateTimeOffset? At = null);

/// <summary>Who wrote a plan of a Planning step: the step's own model or <c>steps.planning.second_plan</c>.</summary>
public enum PlanAuthor
{
    First,
    Second,
}

/// <summary>One of the two plans of a Planning step (T-034), kept so a retry reruns only the plan that failed.</summary>
public sealed record PlanDraft(PlanAuthor Author, string Executor, string Model, int Attempt, string PlanJson);

/// <summary>What an agent execution leaves in Factory DB: log lines, tokens, limit readings, CLI details.</summary>
public sealed class AgentRunRepository(NpgsqlDataSource dataSource)
{
    /// <summary>Channel of <c>pg_notify</c> sent for every batch of log lines: <c>{"task_id", "first_id", "last_id"}</c>.</summary>
    public const string LogsChannel = "agent_logs";

    private const int MaxLineLength = 4000;

    public async Task AddLogsAsync(
        long taskId, long stepRunId, long executionId, IReadOnlyList<AgentLogLine> lines, CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0)
        {
            return;
        }

        await using var command = dataSource.CreateCommand(
            """
            WITH inserted AS (
                INSERT INTO agent_logs (task_id, step_run_id, step_execution_id, at, kind, text)
                SELECT @task_id, @step_run_id, @execution_id, at, kind, text
                FROM unnest(@at, @kind, @text) AS l(at, kind, text)
                RETURNING id
            )
            SELECT pg_notify('agent_logs', json_build_object('task_id', @task_id, 'first_id', min(id), 'last_id', max(id))::text) FROM inserted
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("step_run_id", stepRunId);
        command.Parameters.Add(new NpgsqlParameter("execution_id", NpgsqlDbType.Bigint) { Value = (object?)executionId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = lines.Select(l => l.At).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = lines.Select(l => Kind(l.Kind)).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("text", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = lines.Select(l => l.Text.Length > MaxLineLength ? l.Text[..MaxLineLength] + "…" : l.Text).ToArray(),
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentLogEntry>> ListLogsAsync(long taskId, long afterId = 0, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, task_id, step_run_id, at, kind, text FROM agent_logs WHERE task_id = @task_id AND id > @after ORDER BY id");
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("after", afterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<AgentLogEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new AgentLogEntry(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetFieldValue<DateTimeOffset>(3),
                Enum.Parse<AgentLogKind>(reader.GetString(4), ignoreCase: true), reader.GetString(5)));
        }

        return lines;
    }

    public async Task AddTokenUsageAsync(long taskId, long? executionId, TokenUsageRecord usage, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO token_usage (step_execution_id, task_id, project_id, provider, model, input_tokens, cache_read_tokens,
                                     cache_write_tokens, output_tokens, cost_usd)
            SELECT @execution_id, t.id, t.project_id, @provider, @model, @input, @cache_read, @cache_write, @output, @cost
            FROM tasks t WHERE t.id = @task_id
            """);
        command.Parameters.Add(new NpgsqlParameter("execution_id", NpgsqlDbType.Bigint) { Value = (object?)executionId ?? DBNull.Value });
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("provider", usage.Provider);
        command.Parameters.AddWithValue("model", usage.Model);
        command.Parameters.AddWithValue("input", usage.Input);
        command.Parameters.AddWithValue("cache_read", usage.CacheRead);
        command.Parameters.AddWithValue("cache_write", usage.CacheWrite);
        command.Parameters.AddWithValue("output", usage.Output);
        command.Parameters.Add(new NpgsqlParameter("cost", NpgsqlDbType.Numeric) { Value = (object?)usage.CostUsd ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Tokens a project spent outside any task: the memory lint (T-032).</summary>
    public async Task AddProjectTokenUsageAsync(long projectId, TokenUsageRecord usage, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO token_usage (project_id, provider, model, input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd)
            VALUES (@project_id, @provider, @model, @input, @cache_read, @cache_write, @output, @cost)
            """);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("provider", usage.Provider);
        command.Parameters.AddWithValue("model", usage.Model);
        command.Parameters.AddWithValue("input", usage.Input);
        command.Parameters.AddWithValue("cache_read", usage.CacheRead);
        command.Parameters.AddWithValue("cache_write", usage.CacheWrite);
        command.Parameters.AddWithValue("output", usage.Output);
        command.Parameters.Add(new NpgsqlParameter("cost", NpgsqlDbType.Numeric) { Value = (object?)usage.CostUsd ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddRateLimitAsync(RateLimitReading reading, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO rate_limit_snapshots (provider, limit_window, used_percent, status, resets_at)
            VALUES (@provider, @window, @used, @status, @resets_at);
            SELECT pg_notify('rate_limits', @provider);
            """);
        command.Parameters.AddWithValue("provider", reading.Provider);
        command.Parameters.AddWithValue("window", reading.Window);
        command.Parameters.AddWithValue("used", Math.Round(reading.UsedPercent, 2));
        command.Parameters.AddWithValue("status", reading.Status);
        command.Parameters.Add(new NpgsqlParameter("resets_at", NpgsqlDbType.TimestampTz) { Value = (object?)reading.ResetsAt ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Latest reading per provider and window, for the limits panel and the budget. Readings are stored when a CLI
    /// exits, so a long session can store an older reading after a newer one: within one window instance (the same
    /// reset time) use only grows, so the fullest reading wins there; a later reset time is a newer window.
    /// </summary>
    public async Task<IReadOnlyList<RateLimitReading>> LatestRateLimitsAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT DISTINCT ON (provider, limit_window) provider, limit_window, used_percent, status, resets_at, at
            FROM rate_limit_snapshots
            ORDER BY provider, limit_window, resets_at DESC NULLS LAST,
                     CASE WHEN resets_at IS NULL THEN 0 WHEN status = 'blocked' THEN 2 WHEN status = 'near_limit' THEN 1 ELSE 0 END DESC,
                     CASE WHEN resets_at IS NULL THEN 0 ELSE used_percent END DESC,
                     at DESC, id DESC
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var readings = new List<RateLimitReading>();
        while (await reader.ReadAsync(cancellationToken))
        {
            readings.Add(new RateLimitReading(
                reader.GetString(0), reader.GetString(1), reader.GetDecimal(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return readings;
    }

    /// <summary>CLI details of an execution: version, the agent's session id and the raw stream file.</summary>
    public async Task SetExecutionDetailsAsync(
        long executionId, string? cliVersion, string? sessionId, string? rawLogPath, int? exitCode, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE step_executions
            SET cli_version = coalesce(@cli_version, cli_version), agent_session_id = coalesce(@session_id, agent_session_id),
                raw_log_path = coalesce(@raw_log_path, raw_log_path), exit_code = coalesce(@exit_code, exit_code)
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.Add(new NpgsqlParameter("cli_version", NpgsqlDbType.Text) { Value = (object?)cliVersion ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Text) { Value = (object?)sessionId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("raw_log_path", NpgsqlDbType.Text) { Value = (object?)rawLogPath ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("exit_code", NpgsqlDbType.Integer) { Value = (object?)exitCode ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The latest acceptance report of a task (ADR-0011) written after step run <paramref name="afterStepRun"/> (the
    /// start of the current attempt): gates, coverage, surviving mutants.
    /// </summary>
    public async Task<string?> LatestAcceptanceReportAsync(long taskId, long afterStepRun = 0, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT report::text FROM acceptance_reports WHERE task_id = @task_id AND step_run_id > @after ORDER BY step_run_id DESC, iteration DESC LIMIT 1");
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("after", afterStepRun);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps a finished plan of a Planning step (T-034), only while <paramref name="worker"/> still holds the step at
    /// that attempt: a worker that lost its lease must not leave a plan for the next attempt to reuse. A plan already
    /// kept for that author stays. Returns whether the plan was kept now.
    /// </summary>
    public async Task<bool> AddPlanDraftAsync(
        long taskId, long stepRunId, string worker, PlanDraft draft, string? sessionId = null, string? rawLogPath = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO plan_drafts (task_id, step_run_id, author, executor, model, attempt, agent_session_id, raw_log_path, plan)
            SELECT @task_id, @step_run_id, @author, @executor, @model, @attempt, @session_id, @raw_log_path, @plan::jsonb
            FROM step_runs
            WHERE id = @step_run_id AND task_id = @task_id AND status = 'running' AND lease_owner = @worker AND attempt = @attempt
            ON CONFLICT (step_run_id, author) DO NOTHING
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("step_run_id", stepRunId);
        command.Parameters.AddWithValue("worker", worker);
        command.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Text) { Value = (object?)sessionId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("raw_log_path", NpgsqlDbType.Text) { Value = (object?)rawLogPath ?? DBNull.Value });
        command.Parameters.AddWithValue("author", draft.Author == PlanAuthor.First ? "first" : "second");
        command.Parameters.AddWithValue("executor", draft.Executor);
        command.Parameters.AddWithValue("model", draft.Model);
        command.Parameters.AddWithValue("attempt", draft.Attempt);
        command.Parameters.AddWithValue("plan", draft.PlanJson);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The plans kept for a Planning step run, first author first.</summary>
    public async Task<IReadOnlyList<PlanDraft>> ListPlanDraftsAsync(long stepRunId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT author, executor, model, attempt, plan::text FROM plan_drafts WHERE step_run_id = @step_run_id ORDER BY author");
        command.Parameters.AddWithValue("step_run_id", stepRunId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var drafts = new List<PlanDraft>();
        while (await reader.ReadAsync(cancellationToken))
        {
            drafts.Add(new PlanDraft(
                reader.GetString(0) == "first" ? PlanAuthor.First : PlanAuthor.Second,
                reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
        }

        return drafts;
    }

    private static string Kind(AgentLogKind kind) => kind switch
    {
        AgentLogKind.Tool => "tool",
        AgentLogKind.Message => "message",
        AgentLogKind.Result => "result",
        _ => "error",
    };
}
