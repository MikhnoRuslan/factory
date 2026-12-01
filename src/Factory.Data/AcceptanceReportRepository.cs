using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>An acceptance report row: one per acceptance run of a task (ADR-0011); <see cref="Iteration"/> 0 is the first run.</summary>
public sealed record AcceptanceReportRow(
    long Id,
    long TaskId,
    long StepRunId,
    int Iteration,
    string Commit,
    bool Passed,
    decimal? NewLineCoverage,
    decimal? MutationScore,
    string ReportJson,
    DateTimeOffset CreatedAt);

public sealed class AcceptanceReportRepository(NpgsqlDataSource dataSource)
{
    /// <summary>
    /// The iteration of an acceptance step run: how many acceptance runs of the task came before it. A retried step
    /// keeps its iteration, so its report replaces the one a dead attempt may have written.
    /// </summary>
    public async Task<int> IterationOfAsync(long taskId, long stepRunId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM acceptance_reports WHERE task_id = @task_id AND step_run_id < @step_run_id");
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("step_run_id", stepRunId);
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<long> SaveAsync(
        long taskId, long stepRunId, int iteration, string commit, bool passed, decimal? newLineCoverage, decimal? mutationScore, string reportJson,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await SaveAsync(connection, null, taskId, stepRunId, iteration, commit, passed, newLineCoverage, mutationScore, reportJson, cancellationToken);
    }

    /// <summary>Saves in the caller's transaction: the acceptance step stores its report with its result.</summary>
    public static async Task<long> SaveAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long taskId, long stepRunId, int iteration, string commit, bool passed, decimal? newLineCoverage, decimal? mutationScore, string reportJson,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO acceptance_reports (task_id, step_run_id, iteration, commit_sha, passed, new_line_coverage, mutation_score, report)
            VALUES (@task_id, @step_run_id, @iteration, @commit, @passed, @coverage, @mutation, @report)
            ON CONFLICT (task_id, iteration) DO UPDATE
            SET step_run_id = excluded.step_run_id, commit_sha = excluded.commit_sha, passed = excluded.passed,
                new_line_coverage = excluded.new_line_coverage, mutation_score = excluded.mutation_score,
                report = excluded.report, created_at = now()
            RETURNING id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("task_id", taskId);
        command.Parameters.AddWithValue("step_run_id", stepRunId);
        command.Parameters.AddWithValue("iteration", iteration);
        command.Parameters.AddWithValue("commit", commit);
        command.Parameters.AddWithValue("passed", passed);
        command.Parameters.Add(new NpgsqlParameter("coverage", NpgsqlDbType.Numeric) { Value = (object?)Round(newLineCoverage) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("mutation", NpgsqlDbType.Numeric) { Value = (object?)Round(mutationScore) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("report", NpgsqlDbType.Jsonb) { Value = reportJson });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<AcceptanceReportRow>> ListAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, task_id, step_run_id, iteration, commit_sha, passed, new_line_coverage, mutation_score, report::text, created_at
            FROM acceptance_reports WHERE task_id = @task_id ORDER BY iteration
            """);
        command.Parameters.AddWithValue("task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<AcceptanceReportRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AcceptanceReportRow(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4), reader.GetBoolean(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6), reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                reader.GetString(8), reader.GetFieldValue<DateTimeOffset>(9)));
        }

        return rows;
    }

    /// <summary>numeric(5,2): percent with two decimals.</summary>
    private static decimal? Round(decimal? value) => value is { } v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;
}
