using System.Text.RegularExpressions;
using Factory.Testing;

namespace Factory.Data.Tests;

/// <summary>The text values the repositories write must be exactly the values the CHECK constraints allow.</summary>
public sealed partial class SchemaValuesTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    public static TheoryData<string, string, string[]> Columns => new()
    {
        { "projects", "scm", [.. DbValues.Scm.DbValues] },
        { "project_profiles", "source", [.. DbValues.ProfileSource.DbValues] },
        { "projects", "files_source", [.. DbValues.FilesSource.DbValues] },
        { "project_file_versions", "origin", [.. DbValues.FilesOrigin.DbValues] },
        { "tasks", "source", [.. DbValues.TaskSource.DbValues] },
        { "tasks", "status", [.. DbValues.TaskStatus.DbValues] },
        { "tasks", "waiting_kind", [.. DbValues.WaitingKind.DbValues] },
        { "tasks", "outcome", [.. DbValues.TaskOutcome.DbValues] },
        { "task_events", "actor", [.. DbValues.EventActor.DbValues] },
        { "tasks", "stop_code", [.. DbValues.StopCode.DbValues] },
        { "step_runs", "kind", [.. DbValues.StepKind.DbValues] },
        { "step_runs", "executor", [.. DbValues.Executor.DbValues] },
        { "step_runs", "effort", [.. DbValues.Effort.DbValues] },
        { "step_runs", "status", [.. DbValues.StepRunStatus.DbValues] },
        { "human_actions", "kind", [.. DbValues.HumanActionKind.DbValues] },
        { "human_actions", "result", [.. DbValues.HumanActionResult.DbValues] },
        { "rate_limit_snapshots", "status", [.. DbValues.LimitStatus.DbValues] },
        { "memory_facts", "type", [.. DbValues.FactType.DbValues] },
        { "memory_facts", "status", [.. DbValues.FactStatus.DbValues] },
        { "memory_facts", "source", [.. DbValues.FactSourceKind.DbValues] },
        { "memory_facts", "conflict_change", [.. DbValues.ConflictChange.DbValues] },
        { "memory_events", "kind", [.. DbValues.MemoryEventKind.DbValues] },
        { "memory_events", "actor", [.. DbValues.MemoryActor.DbValues] },
        { "memory_candidates", "status", [.. DbValues.CandidateStatus.DbValues] },
        { "memory_candidates", "type", [.. DbValues.FactType.DbValues] },
        { "eval_runs", "status", [.. DbValues.EvalRunStatus.DbValues] },
        { "eval_case_results", "category", [.. DbValues.EvalCategory.DbValues] },
        { "eval_case_results", "expected", [.. DbValues.EvalOutcome.DbValues] },
        { "eval_case_results", "status", [.. DbValues.EvalCaseStatus.DbValues] },
        { "eval_case_results", "actual", [.. DbValues.EvalActual.DbValues] },
        { "eval_runs", "suite", [.. DbValues.EvalSuite.DbValues] },
        { "eval_case_results", "suite", [.. DbValues.EvalSuite.DbValues] },
        { "eval_case_trials", "suite_after", [.. DbValues.EvalSuite.DbValues] },
        { "eval_case_trials", "actual", [.. DbValues.EvalActual.DbValues] },
        { "notifications", "waiting_kind", [.. DbValues.WaitingKind.DbValues] },
        { "notifications", "status", [.. DbValues.NotificationStatus.DbValues] },
        { "notifications", "skip_reason", [.. DbValues.NotificationSkip.DbValues] },
        { "tasks", "risk_level", [.. DbValues.RiskLevel.DbValues] },
    };

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task Check_constraint_allows_exactly_the_mapped_values(string table, string column, string[] mapped)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = @name");
        command.Parameters.AddWithValue("name", $"{table}_{column}_check");
        var definition = (string?)await command.ExecuteScalarAsync(Ct);

        Assert.NotNull(definition);
        // `col IN (...)` is stored as `col = ANY (ARRAY[...])`; `NOT IN` would be `<> ALL` with the same literals.
        Assert.Contains("= ANY (ARRAY[", definition, StringComparison.Ordinal);
        Assert.DoesNotContain("<> ALL", definition, StringComparison.Ordinal);
        var allowed = QuotedValue().Matches(definition).Select(m => m.Groups[1].Value);
        Assert.Equal(mapped.Order(StringComparer.Ordinal), allowed.Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"'([a-z_]+)'::text")]
    private static partial Regex QuotedValue();
}
