using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace Factory.Data;

/// <summary>A memory operation refused by its rules: <c>fact_unknown</c>, <c>fact_invalid_state</c> or <c>fact_invalid</c>.</summary>
public sealed class MemoryException(string code, long? factId = null) : Exception(code)
{
    public string Code { get; } = code;
    public long? FactId { get; } = factId;
}

public sealed record MemoryEventRow(
    long Id,
    long ProjectId,
    DateTimeOffset At,
    MemoryEventKind Kind,
    MemoryActor Actor,
    long? FactId,
    long? TaskId,
    MemoryReviewAction? Resolution,
    int? Checked,
    int? Flagged,
    string? Note);

/// <summary>A proposal for memory from a task, before or after the curator.</summary>
public sealed record MemoryCandidate(
    long Id,
    long ProjectId,
    long TaskId,
    long? StepRunId,
    FactSource Source,
    FactType? Type,
    string Area,
    string Text,
    IReadOnlyList<string> Scope,
    IReadOnlyList<Evidence> Evidence,
    CandidateStatus Status,
    long? FactId);

/// <summary>A candidate to add: only its verified evidence; none means a guess.</summary>
public sealed record NewCandidate(
    FactSource Source,
    FactType? Type,
    string Area,
    string Text,
    IReadOnlyList<string> Scope,
    IReadOnlyList<Evidence> Evidence,
    long? StepRunId = null);

/// <summary>A contradiction a step backed with evidence that held: the fact is flagged.</summary>
public sealed record StepContradiction(long FactId, string Note);

/// <summary>What one step's answer gives memory: candidates, contradictions with evidence, the facts it cited.</summary>
public sealed record StepLearnings(IReadOnlyList<NewCandidate> Candidates, IReadOnlyList<StepContradiction> Contradictions, IReadOnlyList<long> Cited);

/// <summary>
/// What a task's steps were given, what they cited, what the task taught memory and which guesses (candidates without
/// evidence that held) were dropped.
/// </summary>
public sealed record TaskMemoryRow(IReadOnlyList<MemoryFact> Given, IReadOnlyList<long> Cited, IReadOnlyList<MemoryFact> Learned, IReadOnlyList<string> Dropped);

/// <summary>
/// Project memory in Factory DB (T-031, ADR-0018). Every change of a project's memory takes the project's advisory
/// lock, so the curator and a human never decide on the same facts at once, and every change is logged in
/// <c>memory_events</c>. The lifecycle keeps one rule: there are never two active versions of a fact.
/// </summary>
public sealed class MemoryRepository(NpgsqlDataSource dataSource)
{
    /// <summary>Channel of <c>pg_notify</c> sent once per transaction that logged a memory event: <c>{"project_id"}</c>.</summary>
    public const string Channel = "memory";

    internal const int LockSpace = 1835363181;

    private const string Columns =
        """
        f.id, f.project_id, f.type, f.area, f.text, f.scope, f.evidence::text, f.source, f.source_task_id, f.source_step,
        f.source_author, f.status, f.supersedes, f.conflict_fact_id, f.conflict_note, f.conflict_change, f.conflict_from,
        f.stale_reason::text, f.version, f.created_at, f.updated_at, f.confirmed_at, f.given, f.cited, f.last_given_at
        """;

    private static readonly string[] Terminal = ["done", "stopped", "cancelled"];

    // ---------- reading ----------

    public async Task<IReadOnlyList<MemoryFact>> ListAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM memory_facts f WHERE f.project_id = @project ORDER BY f.id");
        command.Parameters.AddWithValue("project", projectId);
        return await ReadFactsAsync(command, cancellationToken);
    }

    public async Task<MemoryFact?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM memory_facts f WHERE f.id = @id");
        command.Parameters.AddWithValue("id", id);
        return (await ReadFactsAsync(command, cancellationToken)).SingleOrDefault();
    }

    /// <summary>The project's log, newest first.</summary>
    public async Task<IReadOnlyList<MemoryEventRow>> ListEventsAsync(long projectId, int limit = 500, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, project_id, at, kind, actor, fact_id, task_id, resolution, (counts->>'checked')::int, (counts->>'flagged')::int, note
            FROM memory_events WHERE project_id = @project ORDER BY id DESC LIMIT @limit
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<MemoryEventRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new MemoryEventRow(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2),
                DbValues.MemoryEventKind.FromDb(reader.GetString(3)), DbValues.MemoryActor.FromDb(reader.GetString(4)),
                NullableLong(reader, 5), NullableLong(reader, 6),
                reader.IsDBNull(7) ? null : DbValues.MemoryReviewAction.FromDb(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }

        return events;
    }

    public async Task<TaskMemoryRow> TaskMemoryAsync(long taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Given facts as they were given: the version's text, with the fact's current status for navigation.
        await using var given = new NpgsqlCommand(
            $"""
            SELECT DISTINCT ON (f.id) {Columns}, v.type, v.area, v.text, v.scope, v.evidence::text, v.version
            FROM memory_receipts r
            JOIN memory_facts f ON f.id = r.fact_id
            JOIN memory_fact_versions v ON v.fact_id = r.fact_id AND v.version = r.version
            WHERE r.task_id = @task AND r.given
            ORDER BY f.id, r.step_run_id
            """,
            connection);
        given.Parameters.AddWithValue("task", taskId);
        var givenFacts = await ReadVersionedAsync(given, cancellationToken);

        await using var cited = new NpgsqlCommand(
            "SELECT DISTINCT fact_id FROM memory_receipts WHERE task_id = @task AND cited ORDER BY fact_id", connection);
        cited.Parameters.AddWithValue("task", taskId);
        var citedIds = new List<long>();
        await using (var reader = await cited.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                citedIds.Add(reader.GetInt64(0));
            }
        }

        await using var learned = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM memory_facts f
            WHERE f.id IN (SELECT fact_id FROM memory_candidates WHERE task_id = @task AND fact_id IS NOT NULL)
            ORDER BY f.id
            """,
            connection);
        learned.Parameters.AddWithValue("task", taskId);
        var learnedFacts = await ReadFactsAsync(learned, cancellationToken);

        await using var dropped = new NpgsqlCommand(
            "SELECT text FROM memory_candidates WHERE task_id = @task AND status = 'dropped' AND evidence = '[]'::jsonb ORDER BY id", connection);
        dropped.Parameters.AddWithValue("task", taskId);
        var droppedTexts = new List<string>();
        await using (var reader = await dropped.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                droppedTexts.Add(reader.GetString(0));
            }
        }

        return new TaskMemoryRow(givenFacts, citedIds, learnedFacts, droppedTexts);
    }

    // ---------- candidates and the curator's queue ----------

    /// <summary>
    /// Records what a step proposed. A step run's earlier pending candidates are replaced: a retried step proposes
    /// again, and only its last attempt counts.
    /// </summary>
    public async Task AddCandidatesAsync(long taskId, long? stepRunId, IReadOnlyList<NewCandidate> candidates, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await AddCandidatesAsync(connection, transaction, taskId, stepRunId, candidates, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// A step's learnings, in the transaction that completes the step: they count only when the worker that ran the
    /// step still owned it.
    /// </summary>
    public static async Task SaveStepAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long stepRunId, StepLearnings learnings, CancellationToken cancellationToken)
    {
        await AddCandidatesAsync(connection, transaction, taskId, stepRunId, learnings.Candidates, cancellationToken);
        foreach (var contradiction in learnings.Contradictions)
        {
            await FlagContradictionAsync(connection, transaction, taskId, contradiction.FactId, contradiction.Note, cancellationToken);
        }

        await RecordCitedAsync(connection, transaction, taskId, stepRunId, learnings.Cited, cancellationToken);
    }

    private static async Task AddCandidatesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long? stepRunId, IReadOnlyList<NewCandidate> candidates,
        CancellationToken cancellationToken)
    {
        if (stepRunId is not null)
        {
            await using var clear = new NpgsqlCommand(
                "DELETE FROM memory_candidates WHERE task_id = @task AND step_run_id = @step AND status = 'pending'", connection, transaction);
            clear.Parameters.AddWithValue("task", taskId);
            clear.Parameters.AddWithValue("step", stepRunId.Value);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertCandidatesAsync(connection, transaction, taskId, candidates, cancellationToken);
    }

    /// <summary>Ended tasks whose human answers, decisions and acceptance findings were not turned into candidates yet.</summary>
    public async Task<IReadOnlyList<long>> TasksToHarvestAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT t.id FROM tasks t
            WHERE t.status = ANY(@terminal) AND NOT EXISTS (SELECT 1 FROM memory_harvests h WHERE h.task_id = t.id)
              -- Tasks of eval runs teach the factory nothing (ADR-0016).
              AND t.project_id IN (SELECT id FROM projects WHERE eval_run_id IS NULL)
            ORDER BY t.finished_at NULLS FIRST, t.id LIMIT @limit
            """);
        command.Parameters.AddWithValue("terminal", Terminal);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadIdsAsync(command, cancellationToken);
    }

    /// <summary>Adds a finished task's own candidates once; false when the task was harvested already.</summary>
    public async Task<bool> HarvestAsync(long taskId, IReadOnlyList<NewCandidate> candidates, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var mark = new NpgsqlCommand(
            "INSERT INTO memory_harvests (task_id) VALUES (@task) ON CONFLICT DO NOTHING", connection, transaction);
        mark.Parameters.AddWithValue("task", taskId);
        if (await mark.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            return false;
        }

        await InsertCandidatesAsync(connection, transaction, taskId, candidates, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Ended tasks with candidates waiting for the curator, oldest first.</summary>
    public async Task<IReadOnlyList<long>> TasksToCurateAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT t.id FROM tasks t
            WHERE t.status = ANY(@terminal)
              AND EXISTS (SELECT 1 FROM memory_candidates c WHERE c.task_id = t.id AND c.status = 'pending')
              AND t.project_id IN (SELECT id FROM projects WHERE eval_run_id IS NULL)
            ORDER BY t.finished_at NULLS FIRST, t.id LIMIT @limit
            """);
        command.Parameters.AddWithValue("terminal", Terminal);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadIdsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryCandidate>> CandidatesAsync(long taskId, bool pendingOnly, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, project_id, task_id, step_run_id, source, source_step, source_author, type, area, text, scope, evidence::text, status, fact_id
            FROM memory_candidates WHERE task_id = @task AND (NOT @pending OR status = 'pending') ORDER BY id
            """);
        command.Parameters.AddWithValue("task", taskId);
        command.Parameters.AddWithValue("pending", pendingOnly);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<MemoryCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            candidates.Add(new MemoryCandidate(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), NullableLong(reader, 3),
                Source(reader.GetString(4), reader.GetInt64(2), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)),
                reader.IsDBNull(7) ? null : DbValues.FactType.FromDb(reader.GetString(7)),
                reader.GetString(8), reader.GetString(9), reader.GetFieldValue<string[]>(10), ReadEvidence(reader.GetString(11)),
                DbValues.CandidateStatus.FromDb(reader.GetString(12)), NullableLong(reader, 13)));
        }

        return candidates;
    }

    /// <summary>
    /// Applies the curator's decisions on a task's pending candidates (a candidate without a decision was not sent to
    /// the curator: a guess). Candidates decided meanwhile are skipped. Returns what became of each candidate.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, ApplyOutcome>> ApplyAsync(
        long projectId, IReadOnlyList<(MemoryCandidate Candidate, CuratorDecision? Decision)> decisions, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, projectId, cancellationToken);
        var outcomes = new Dictionary<long, ApplyOutcome>();
        foreach (var (candidate, decision) in decisions)
        {
            if (!await IsPendingAsync(connection, transaction, candidate.Id, cancellationToken))
            {
                continue;
            }

            var active = await ActiveAsync(connection, transaction, projectId, cancellationToken);
            var text = FactRules.Cut((decision?.Text is { Length: > 0 } rewritten ? rewritten : candidate.Text).Trim(), FactRules.MaxText);
            var area = FactRules.Cut((decision?.Area is { Length: > 0 } newArea ? newArea : candidate.Area).Trim(), FactRules.MaxArea);
            var scope = FactRules.Clean(decision?.Scope ?? candidate.Scope);
            var type = decision?.Type ?? candidate.Type ?? FactType.Convention;
            // The curator's rewrite obeys the same limits as a human's fact; one that does not is not kept.
            var outcome = decision is null || FactRules.Validate(new FactInput(type, area, text, scope)).Count > 0
                ? new ApplyOutcome.Drop(decision is null ? MemoryRules.NoEvidence : MemoryRules.CuratorDropped)
                : MemoryRules.Decide(candidate.Evidence.Count, decision, text, scope, active);
            outcomes[candidate.Id] = outcome;

            switch (outcome)
            {
                case ApplyOutcome.Drop:
                    await DecideCandidateAsync(connection, transaction, candidate.Id, CandidateStatus.Dropped, null, cancellationToken);
                    await EventAsync(connection, transaction, projectId, MemoryEventKind.Dropped, MemoryActor.Curator,
                        taskId: candidate.TaskId, note: FactRules.Cut(candidate.Text, FactRules.MaxText), cancellationToken: cancellationToken);
                    break;

                case ApplyOutcome.Merge merge:
                    var target = active.First(f => f.Id == merge.FactId);
                    await using (var update = new NpgsqlCommand(
                        "UPDATE memory_facts SET evidence = @evidence, confirmed_at = now(), updated_at = now() WHERE id = @id", connection, transaction))
                    {
                        update.Parameters.AddWithValue("id", merge.FactId);
                        update.Parameters.Add(Jsonb("evidence", WriteEvidence(FactRules.Merge(target.Evidence, candidate.Evidence))));
                        await update.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await DecideCandidateAsync(connection, transaction, candidate.Id, CandidateStatus.Merged, merge.FactId, cancellationToken);
                    await EventAsync(connection, transaction, projectId, MemoryEventKind.Merged, MemoryActor.Curator, merge.FactId, candidate.TaskId,
                        cancellationToken: cancellationToken);
                    break;

                case ApplyOutcome.Conflict conflict:
                    var waiting = await InsertFactAsync(connection, transaction, projectId,
                        new FactInput(type, area, text, scope), candidate.Evidence, candidate.Source, FactStatus.Conflict,
                        new FactConflict(conflict.FactId, conflict.Note), cancellationToken);
                    await DecideCandidateAsync(connection, transaction, candidate.Id, CandidateStatus.Conflict, waiting, cancellationToken);
                    await EventAsync(connection, transaction, projectId, MemoryEventKind.Conflict, MemoryActor.Curator, waiting, candidate.TaskId,
                        cancellationToken: cancellationToken);
                    break;

                case ApplyOutcome.Apply:
                    var applied = await InsertFactAsync(connection, transaction, projectId,
                        new FactInput(type, area, text, scope), candidate.Evidence, candidate.Source, FactStatus.Active, null, cancellationToken);
                    await DecideCandidateAsync(connection, transaction, candidate.Id, CandidateStatus.Applied, applied, cancellationToken);
                    await EventAsync(connection, transaction, projectId, MemoryEventKind.Learned, MemoryActor.Curator, applied, candidate.TaskId,
                        cancellationToken: cancellationToken);
                    break;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return outcomes;
    }

    // ---------- what steps report ----------

    /// <summary>
    /// An agent found the code saying otherwise than an active fact of the task's project: the fact is flagged at once
    /// and is not given to agents until a human confirms or retires it. False when there is no such active fact.
    /// </summary>
    public async Task<bool> FlagContradictionAsync(long taskId, long factId, string note, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var flagged = await FlagContradictionAsync(connection, transaction, taskId, factId, note, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return flagged;
    }

    private static async Task<bool> FlagContradictionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long factId, string note, CancellationToken cancellationToken)
    {
        var projectId = await TaskProjectAsync(connection, transaction, taskId, cancellationToken);
        await LockAsync(connection, transaction, projectId, cancellationToken);
        await using var update = new NpgsqlCommand(
            """
            UPDATE memory_facts SET status = 'stale', stale_reason = @reason, updated_at = now()
            WHERE id = @id AND project_id = @project AND status = 'active'
            """,
            connection,
            transaction);
        update.Parameters.AddWithValue("id", factId);
        update.Parameters.AddWithValue("project", projectId);
        update.Parameters.Add(Jsonb("reason", WriteStale(StaleReason.Contradiction(taskId, FactRules.Cut(note.Trim(), FactRules.MaxText)))));
        if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            return false;
        }

        await EventAsync(connection, transaction, projectId, MemoryEventKind.Flagged, MemoryActor.Orchestrator, factId, taskId, cancellationToken: cancellationToken);
        return true;
    }

    /// <summary>
    /// The facts a step said it relied on; ids of other projects' facts are ignored. Each step counts once per fact,
    /// a retried step included.
    /// </summary>
    public async Task RecordCitedAsync(long taskId, long stepRunId, IReadOnlyCollection<long> factIds, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await RecordCitedAsync(connection, transaction, taskId, stepRunId, factIds, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RecordCitedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, long stepRunId, IReadOnlyCollection<long> factIds,
        CancellationToken cancellationToken)
    {
        if (factIds.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            """
            WITH cited AS (
                INSERT INTO memory_receipts AS r (step_run_id, task_id, fact_id, version, cited)
                SELECT @step, @task, f.id, f.version, true
                FROM memory_facts f JOIN tasks t ON t.project_id = f.project_id
                WHERE t.id = @task AND f.id = ANY(@ids)
                ON CONFLICT (step_run_id, fact_id) DO UPDATE SET cited = true WHERE NOT r.cited
                RETURNING r.fact_id
            )
            UPDATE memory_facts SET cited = cited + 1 WHERE id IN (SELECT fact_id FROM cited)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("step", stepRunId);
        command.Parameters.AddWithValue("task", taskId);
        command.Parameters.AddWithValue("ids", factIds.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------- giving facts to steps ----------

    /// <summary>
    /// The facts a step run was given before, in the versions it was given, or null when it was given none yet: a rerun
    /// of the step gets the same snapshot, whatever happened to memory since.
    /// </summary>
    public async Task<IReadOnlyList<MemoryFact>?> SnapshotAsync(long stepRunId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}, v.type, v.area, v.text, v.scope, v.evidence::text, v.version
            FROM memory_receipts r
            JOIN memory_facts f ON f.id = r.fact_id
            JOIN memory_fact_versions v ON v.fact_id = r.fact_id AND v.version = r.version
            WHERE r.step_run_id = @step AND r.given
            ORDER BY f.id
            """,
            connection);
        command.Parameters.AddWithValue("step", stepRunId);
        var facts = await ReadVersionedAsync(command, cancellationToken);
        return facts.Count == 0 ? null : facts;
    }

    /// <summary>
    /// Records what a step run is given: a receipt per fact with the version it saw. A fact counts as given once per
    /// step run, however often the step is retried.
    /// </summary>
    public async Task GiveAsync(long taskId, long stepRunId, IReadOnlyList<MemoryFact> facts, CancellationToken cancellationToken = default)
    {
        if (facts.Count == 0)
        {
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            WITH given AS (
                INSERT INTO memory_receipts AS r (step_run_id, task_id, fact_id, version, given)
                SELECT @step, @task, g.fact_id, g.version, true
                FROM unnest(@ids, @versions) AS g (fact_id, version)
                JOIN memory_facts f ON f.id = g.fact_id
                JOIN tasks t ON t.id = @task AND t.project_id = f.project_id
                ON CONFLICT (step_run_id, fact_id) DO UPDATE SET given = true WHERE NOT r.given
                RETURNING r.fact_id
            )
            UPDATE memory_facts SET given = given + 1, last_given_at = now() WHERE id IN (SELECT fact_id FROM given)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("step", stepRunId);
        command.Parameters.AddWithValue("task", taskId);
        command.Parameters.AddWithValue("ids", facts.Select(f => f.Id).ToArray());
        command.Parameters.AddWithValue("versions", facts.Select(f => f.Version).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // ---------- lint ----------

    /// <summary>When the project's memory was last linted, or null when never.</summary>
    public async Task<DateTimeOffset?> LastLintAsync(long projectId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT max(at) FROM memory_events WHERE project_id = @project AND kind = 'lint'");
        command.Parameters.AddWithValue("project", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime at ? new DateTimeOffset(at, TimeSpan.Zero) : null;
    }

    /// <summary>
    /// Applies a lint pass: the flagged facts that are still active, in the version lint judged (a human may have
    /// edited one meanwhile), become <c>stale</c> with their reason, and the pass
    /// is logged with what it checked and flagged. Returns how many facts it flagged.
    /// </summary>
    public async Task<int> LintedAsync(long projectId, int checkedFacts, IReadOnlyList<LintFlag> flags, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, projectId, cancellationToken);
        var flagged = 0;
        foreach (var flag in flags)
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE memory_facts SET status = 'stale', stale_reason = @reason, updated_at = now()
                WHERE id = @id AND project_id = @project AND status = 'active' AND (@version = 0 OR version = @version)
                """,
                connection,
                transaction);
            update.Parameters.AddWithValue("id", flag.FactId);
            update.Parameters.AddWithValue("project", projectId);
            update.Parameters.AddWithValue("version", flag.Version);
            update.Parameters.Add(Jsonb("reason", WriteStale(flag.Reason with { Note = flag.Reason.Note is { } note ? FactRules.Cut(note.Trim(), FactRules.MaxText) : null })));
            if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
            {
                flagged++;
                await EventAsync(connection, transaction, projectId, MemoryEventKind.Flagged, MemoryActor.Lint, flag.FactId, cancellationToken: cancellationToken);
            }
        }

        await EventAsync(connection, transaction, projectId, MemoryEventKind.Lint, MemoryActor.Lint,
            counts: new JsonObject { ["checked"] = checkedFacts, ["flagged"] = flagged }.ToJsonString(), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return flagged;
    }

    // ---------- humans ----------

    /// <summary>A fact a human adds by hand: active at once; the human is its evidence, with any link or file they gave.</summary>
    public async Task<MemoryFact> AddAsync(long projectId, FactInput input, string actor, CancellationToken cancellationToken = default)
    {
        input = Checked(input);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, projectId, cancellationToken);
        var evidence = FactRules.Merge([new Evidence(EvidenceKind.Human, "added by hand")], input.Evidence ?? []);
        var id = await InsertFactAsync(connection, transaction, projectId, input, evidence, new FactSource(FactSourceKind.Manual), FactStatus.Active, null,
            cancellationToken, confirmed: true);
        await EventAsync(connection, transaction, projectId, MemoryEventKind.Added, MemoryActor.Human, id, actorName: actor, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    /// <summary>
    /// A human edits a fact (not a retired one): a new version. The evidence list the form sends replaces the fact's,
    /// the editor is evidence too. A conflict against this fact was judged on the old text, so it asks to compare again.
    /// </summary>
    public async Task<MemoryFact> UpdateAsync(long id, FactInput input, string actor, CancellationToken cancellationToken = default)
    {
        input = Checked(input);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var fact = await LockFactAsync(connection, transaction, id, cancellationToken);
        if (fact.Status == FactStatus.Retired)
        {
            throw new MemoryException("fact_invalid_state", id);
        }

        var evidence = input.Evidence is null
            ? fact.Evidence
            : FactRules.Merge(input.Evidence, [new Evidence(EvidenceKind.Human, "edited by hand")]);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE memory_facts SET type = @type, area = @area, text = @text, scope = @scope, evidence = @evidence,
                version = version + 1, confirmed_at = now(), updated_at = now()
            WHERE id = @id
            RETURNING version
            """,
            connection,
            transaction))
        {
            update.Parameters.AddWithValue("id", id);
            AddFactFields(update, input, evidence);
            var version = (int)(await update.ExecuteScalarAsync(cancellationToken))!;
            await InsertVersionAsync(connection, transaction, id, version, cancellationToken);
        }

        await using (var conflicts = new NpgsqlCommand(
            "UPDATE memory_facts SET conflict_change = 'target_edited', updated_at = now() WHERE status = 'conflict' AND conflict_fact_id = @id",
            connection,
            transaction))
        {
            conflicts.Parameters.AddWithValue("id", id);
            await conflicts.ExecuteNonQueryAsync(cancellationToken);
        }

        await EventAsync(connection, transaction, fact.ProjectId, MemoryEventKind.Edited, MemoryActor.Human, id, actorName: actor, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    /// <summary>
    /// A human's decision on a fact (ADR-0018). On a conflict: <c>accept</c> applies it and retires the fact it
    /// contradicts (recording what it replaced), <c>keep_existing</c> retires it, <c>keep_both</c> applies it next to the
    /// other. Otherwise: <c>confirm</c> a flagged fact, <c>retire</c> or <c>restore</c> one. A retired fact's waiting
    /// conflicts move to its replacement, or apply when there is none; a restored fact's active replacement becomes a
    /// conflict again.
    /// </summary>
    public async Task ReviewAsync(long id, MemoryReviewAction action, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var fact = await LockFactAsync(connection, transaction, id, cancellationToken);
        if (!MemoryRules.Allows(action, fact.Status))
        {
            throw new MemoryException("fact_invalid_state", id);
        }

        var project = fact.ProjectId;
        switch (action)
        {
            case MemoryReviewAction.Accept:
            case MemoryReviewAction.KeepBoth:
            case MemoryReviewAction.KeepExisting:
                var other = fact.Conflict!.FactId;
                var keep = action != MemoryReviewAction.KeepExisting;
                await SetStatusAsync(connection, transaction, id, keep ? FactStatus.Active : FactStatus.Retired, confirm: keep,
                    supersedes: action == MemoryReviewAction.Accept ? other : null, cancellationToken);
                await EventAsync(connection, transaction, project, MemoryEventKind.Resolved, MemoryActor.Human, id, actorName: actor, resolution: action,
                    cancellationToken: cancellationToken);
                if (action == MemoryReviewAction.Accept && await GetAsync(connection, transaction, other, cancellationToken) is { Status: not FactStatus.Retired } old)
                {
                    await SetStatusAsync(connection, transaction, old.Id, FactStatus.Retired, confirm: false, supersedes: null, cancellationToken);
                    await EventAsync(connection, transaction, project, MemoryEventKind.Retired, MemoryActor.Human, old.Id, actorName: actor,
                        cancellationToken: cancellationToken);
                    await AfterRetiredAsync(connection, transaction, project, old.Id, id, cancellationToken);
                }

                break;

            case MemoryReviewAction.Confirm:
                await SetStatusAsync(connection, transaction, id, FactStatus.Active, confirm: true, supersedes: null, cancellationToken);
                await EventAsync(connection, transaction, project, MemoryEventKind.Confirmed, MemoryActor.Human, id, actorName: actor, cancellationToken: cancellationToken);
                break;

            case MemoryReviewAction.Retire:
                await SetStatusAsync(connection, transaction, id, FactStatus.Retired, confirm: false, supersedes: null, cancellationToken);
                await EventAsync(connection, transaction, project, MemoryEventKind.Retired, MemoryActor.Human, id, actorName: actor, cancellationToken: cancellationToken);
                await AfterRetiredAsync(connection, transaction, project, id, null, cancellationToken);
                break;

            case MemoryReviewAction.Restore:
                await SetStatusAsync(connection, transaction, id, FactStatus.Active, confirm: true, supersedes: null, cancellationToken);
                await EventAsync(connection, transaction, project, MemoryEventKind.Restored, MemoryActor.Human, id, actorName: actor, cancellationToken: cancellationToken);
                // The active end of the chain that replaced the fact (directly or through later replacements) waits for
                // a human next to it again, and conflicts waiting on that replacement now wait on the restored fact.
                IReadOnlyList<long> replaced;
                await using (var replacements = new NpgsqlCommand(
                    """
                    WITH RECURSIVE chain AS (
                        SELECT id FROM memory_facts WHERE supersedes = @id
                        UNION
                        SELECT f.id FROM memory_facts f JOIN chain c ON f.supersedes = c.id
                    )
                    UPDATE memory_facts SET status = 'conflict', supersedes = NULL, conflict_fact_id = @id, conflict_note = '',
                        conflict_change = 'target_restored', conflict_from = NULL, updated_at = now()
                    WHERE id IN (SELECT id FROM chain) AND status = 'active'
                    RETURNING id
                    """,
                    connection,
                    transaction))
                {
                    replacements.Parameters.AddWithValue("id", id);
                    replaced = await ReadIdsAsync(replacements, cancellationToken);
                }

                foreach (var replacement in replaced)
                {
                    await EventAsync(connection, transaction, project, MemoryEventKind.Conflict, MemoryActor.Curator, replacement, cancellationToken: cancellationToken);
                    await using var move = new NpgsqlCommand(
                        """
                        UPDATE memory_facts SET conflict_fact_id = @id, conflict_change = 'target_restored', conflict_from = @replacement, updated_at = now()
                        WHERE status = 'conflict' AND conflict_fact_id = @replacement
                        """,
                        connection,
                        transaction);
                    move.Parameters.AddWithValue("id", id);
                    move.Parameters.AddWithValue("replacement", replacement);
                    await move.ExecuteNonQueryAsync(cancellationToken);
                }

                break;
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Facts of a repository's <c>.factory/memory.md</c>, active at once with source <c>repo</c>; returns how many.</summary>
    public async Task<int> ImportAsync(long projectId, IReadOnlyList<FactInput> facts, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, projectId, cancellationToken);
        var imported = 0;
        foreach (var input in facts.Select(FactRules.Clean).Where(f => FactRules.Validate(f).Count == 0))
        {
            var evidence = FactRules.Merge(input.Evidence ?? [], [new Evidence(EvidenceKind.Doc, ".factory/" + MemoryMarkdown.FileName)]);
            var id = await InsertFactAsync(connection, transaction, projectId, input, evidence, new FactSource(FactSourceKind.Repo), FactStatus.Active, null,
                cancellationToken, confirmed: true);
            await EventAsync(connection, transaction, projectId, MemoryEventKind.Imported, MemoryActor.Human, id, cancellationToken: cancellationToken);
            imported++;
        }

        await transaction.CommitAsync(cancellationToken);
        return imported;
    }

    /// <summary>The active facts as <c>memory.md</c>; the export is logged.</summary>
    public async Task<string> ExportAsync(long projectId, string projectName, string actor, CancellationToken cancellationToken = default)
    {
        var markdown = MemoryMarkdown.Write(projectName, (await ListAsync(projectId, cancellationToken)).Where(f => f.Status == FactStatus.Active));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await EventAsync(connection, null, projectId, MemoryEventKind.Exported, MemoryActor.Human, actorName: actor, cancellationToken: cancellationToken);
        return markdown;
    }

    // ---------- lifecycle ----------

    /// <summary>
    /// A fact left memory: conflicts against it move to its replacement and ask to compare again, or, without a
    /// replacement, there is nothing left to contradict and they apply.
    /// </summary>
    private static async Task AfterRetiredAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, long retired, long? replacement, CancellationToken cancellationToken)
    {
        if (replacement is not null)
        {
            await using var move = new NpgsqlCommand(
                """
                UPDATE memory_facts SET conflict_fact_id = @replacement, conflict_change = 'target_replaced', conflict_from = @retired, updated_at = now()
                WHERE status = 'conflict' AND conflict_fact_id = @retired AND id <> @replacement
                """,
                connection,
                transaction);
            move.Parameters.AddWithValue("replacement", replacement.Value);
            move.Parameters.AddWithValue("retired", retired);
            await move.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        // Nothing stands against the waiting facts any more. They may disagree with each other, though: the oldest is
        // applied as the retired fact's replacement (restoring that fact brings the conflict back) and the others wait
        // next to it for a human.
        await using var apply = new NpgsqlCommand(
            """
            UPDATE memory_facts SET status = 'active', supersedes = @retired, conflict_fact_id = NULL, conflict_note = NULL, conflict_change = NULL,
                conflict_from = NULL, confirmed_at = now(), updated_at = now()
            WHERE id = (SELECT min(id) FROM memory_facts WHERE status = 'conflict' AND conflict_fact_id = @retired)
            RETURNING id
            """,
            connection,
            transaction);
        apply.Parameters.AddWithValue("retired", retired);
        var ids = await ReadIdsAsync(apply, cancellationToken);
        if (ids.Count == 0)
        {
            return;
        }

        var applied = ids[0];

        await EventAsync(connection, transaction, projectId, MemoryEventKind.Learned, MemoryActor.Curator, applied, cancellationToken: cancellationToken);
        await AfterRetiredAsync(connection, transaction, projectId, retired, applied, cancellationToken);
    }

    private static async Task SetStatusAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, FactStatus status, bool confirm, long? supersedes, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE memory_facts SET status = @status, conflict_fact_id = NULL, conflict_note = NULL, conflict_change = NULL, conflict_from = NULL,
                stale_reason = CASE WHEN @status = 'active' THEN NULL ELSE stale_reason END,
                supersedes = coalesce(@supersedes, supersedes),
                confirmed_at = CASE WHEN @confirm THEN now() ELSE confirmed_at END,
                updated_at = now()
            WHERE id = @id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", DbValues.FactStatus.ToDb(status));
        command.Parameters.AddWithValue("confirm", confirm);
        command.Parameters.Add(new NpgsqlParameter("supersedes", NpgsqlDbType.Bigint) { Value = (object?)supersedes ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------- helpers ----------

    private static FactInput Checked(FactInput input)
    {
        var clean = FactRules.Clean(input);
        return FactRules.Validate(clean).Count > 0 ? throw new MemoryException("fact_invalid") : clean;
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@space, @project::int)", connection, transaction);
        command.Parameters.AddWithValue("space", LockSpace);
        command.Parameters.AddWithValue("project", projectId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Locks the fact's project, then reads the fact as it is under the lock.</summary>
    private static async Task<MemoryFact> LockFactAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken)
    {
        var fact = await GetAsync(connection, transaction, id, cancellationToken) ?? throw new MemoryException("fact_unknown", id);
        await LockAsync(connection, transaction, fact.ProjectId, cancellationToken);
        return (await GetAsync(connection, transaction, id, cancellationToken))!;
    }

    private static async Task<MemoryFact?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM memory_facts f WHERE f.id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        return (await ReadFactsAsync(command, cancellationToken)).SingleOrDefault();
    }

    private static async Task<IReadOnlyList<MemoryFact>> ActiveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM memory_facts f WHERE f.project_id = @project AND f.status = 'active' ORDER BY f.id", connection, transaction);
        command.Parameters.AddWithValue("project", projectId);
        return await ReadFactsAsync(command, cancellationToken);
    }

    private static async Task<long> TaskProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT project_id FROM tasks WHERE id = @task", connection, transaction);
        command.Parameters.AddWithValue("task", taskId);
        return await command.ExecuteScalarAsync(cancellationToken) as long? ?? throw new InvalidOperationException($"Task {taskId} is gone.");
    }

    private static async Task<bool> IsPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long candidateId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM memory_candidates WHERE id = @id AND status = 'pending' FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", candidateId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task DecideCandidateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long candidateId, CandidateStatus status, long? factId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE memory_candidates SET status = @status, fact_id = @fact, decided_at = now() WHERE id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", candidateId);
        command.Parameters.AddWithValue("status", DbValues.CandidateStatus.ToDb(status));
        command.Parameters.Add(new NpgsqlParameter("fact", NpgsqlDbType.Bigint) { Value = (object?)factId ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertCandidatesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long taskId, IReadOnlyList<NewCandidate> candidates, CancellationToken cancellationToken)
    {
        foreach (var candidate in candidates)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO memory_candidates (project_id, task_id, step_run_id, source, source_step, source_author, type, area, text, scope, evidence)
                SELECT t.project_id, t.id, @step, @source, @source_step, @author, @type, @area, @text, @scope, @evidence
                FROM tasks t WHERE t.id = @task
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("task", taskId);
            insert.Parameters.Add(new NpgsqlParameter("step", NpgsqlDbType.Bigint) { Value = (object?)candidate.StepRunId ?? DBNull.Value });
            insert.Parameters.AddWithValue("source", DbValues.FactSourceKind.ToDb(candidate.Source.Kind));
            insert.Parameters.Add(Text("source_step", candidate.Source.Step is { } step ? DbValues.StepKind.ToDb(step) : null));
            insert.Parameters.Add(Text("author", candidate.Source.Author));
            insert.Parameters.Add(Text("type", candidate.Type is { } type ? DbValues.FactType.ToDb(type) : null));
            insert.Parameters.AddWithValue("area", FactRules.Cut(candidate.Area.Trim(), FactRules.MaxArea));
            insert.Parameters.AddWithValue("text", FactRules.Cut(candidate.Text.Trim(), 4000));
            insert.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = FactRules.Clean(candidate.Scope).ToArray() });
            insert.Parameters.Add(Jsonb("evidence", WriteEvidence(FactRules.Clean(candidate.Evidence))));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<long> InsertFactAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long projectId,
        FactInput input,
        IReadOnlyList<Evidence> evidence,
        FactSource source,
        FactStatus status,
        FactConflict? conflict,
        CancellationToken cancellationToken,
        bool confirmed = false)
    {
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO memory_facts (project_id, type, area, text, scope, evidence, source, source_task_id, source_step, source_author,
                                      status, conflict_fact_id, conflict_note, confirmed_at)
            VALUES (@project, @type, @area, @text, @scope, @evidence, @source, @task, @step, @author, @status, @conflict, @note,
                    CASE WHEN @confirmed THEN now() END)
            RETURNING id
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("project", projectId);
        AddFactFields(insert, input, evidence);
        insert.Parameters.AddWithValue("source", DbValues.FactSourceKind.ToDb(source.Kind));
        insert.Parameters.Add(new NpgsqlParameter("task", NpgsqlDbType.Bigint) { Value = (object?)source.TaskId ?? DBNull.Value });
        insert.Parameters.Add(Text("step", source.Step is { } step ? DbValues.StepKind.ToDb(step) : null));
        insert.Parameters.Add(Text("author", source.Author));
        insert.Parameters.AddWithValue("status", DbValues.FactStatus.ToDb(status));
        insert.Parameters.Add(new NpgsqlParameter("conflict", NpgsqlDbType.Bigint) { Value = (object?)conflict?.FactId ?? DBNull.Value });
        insert.Parameters.Add(Text("note", conflict?.Note));
        insert.Parameters.AddWithValue("confirmed", confirmed);
        var id = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        await InsertVersionAsync(connection, transaction, id, 1, cancellationToken);
        return id;
    }

    private static void AddFactFields(NpgsqlCommand command, FactInput input, IReadOnlyList<Evidence> evidence)
    {
        command.Parameters.AddWithValue("type", DbValues.FactType.ToDb(input.Type));
        command.Parameters.AddWithValue("area", input.Area);
        command.Parameters.AddWithValue("text", input.Text);
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = input.Scope.ToArray() });
        command.Parameters.Add(Jsonb("evidence", WriteEvidence(evidence)));
    }

    private static async Task InsertVersionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, int version, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO memory_fact_versions (fact_id, version, type, area, text, scope, evidence)
            SELECT id, @version, type, area, text, scope, evidence FROM memory_facts WHERE id = @id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("version", version);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long projectId,
        MemoryEventKind kind,
        MemoryActor actor,
        long? factId = null,
        long? taskId = null,
        string? actorName = null,
        MemoryReviewAction? resolution = null,
        string? note = null,
        string? counts = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO memory_events (project_id, kind, actor, actor_name, fact_id, task_id, resolution, note, counts)
            VALUES (@project, @kind, @actor, @actor_name, @fact, @task, @resolution, @note, @counts)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("kind", DbValues.MemoryEventKind.ToDb(kind));
        command.Parameters.AddWithValue("actor", DbValues.MemoryActor.ToDb(actor));
        command.Parameters.Add(Text("actor_name", actorName));
        command.Parameters.Add(new NpgsqlParameter("fact", NpgsqlDbType.Bigint) { Value = (object?)factId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("task", NpgsqlDbType.Bigint) { Value = (object?)taskId ?? DBNull.Value });
        command.Parameters.Add(Text("resolution", resolution is { } r ? DbValues.MemoryReviewAction.ToDb(r) : null));
        command.Parameters.Add(Text("note", note));
        command.Parameters.Add(new NpgsqlParameter("counts", NpgsqlDbType.Jsonb) { Value = (object?)counts ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Facts read with <see cref="Columns"/> followed by a version's type, area, text, scope, evidence and number.</summary>
    private static async Task<IReadOnlyList<MemoryFact>> ReadVersionedAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var facts = new List<MemoryFact>();
        while (await reader.ReadAsync(cancellationToken))
        {
            facts.Add(ReadFact(reader) with
            {
                Type = DbValues.FactType.FromDb(reader.GetString(25)),
                Area = reader.GetString(26),
                Text = reader.GetString(27),
                Scope = reader.GetFieldValue<string[]>(28),
                Evidence = ReadEvidence(reader.GetString(29)),
                Version = reader.GetInt32(30),
            });
        }

        return facts;
    }

    private static async Task<IReadOnlyList<MemoryFact>> ReadFactsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var facts = new List<MemoryFact>();
        while (await reader.ReadAsync(cancellationToken))
        {
            facts.Add(ReadFact(reader));
        }

        return facts;
    }

    private static MemoryFact ReadFact(NpgsqlDataReader reader)
    {
        var conflictId = NullableLong(reader, 13);
        return new MemoryFact
        {
            Id = reader.GetInt64(0),
            ProjectId = reader.GetInt64(1),
            Type = DbValues.FactType.FromDb(reader.GetString(2)),
            Area = reader.GetString(3),
            Text = reader.GetString(4),
            Scope = reader.GetFieldValue<string[]>(5),
            Evidence = ReadEvidence(reader.GetString(6)),
            Source = Source(reader.GetString(7), NullableLong(reader, 8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10)),
            Status = DbValues.FactStatus.FromDb(reader.GetString(11)),
            Supersedes = NullableLong(reader, 12),
            Conflict = conflictId is null
                ? null
                : new FactConflict(conflictId.Value, reader.IsDBNull(14) ? "" : reader.GetString(14),
                    reader.IsDBNull(15) ? null : DbValues.ConflictChange.FromDb(reader.GetString(15)), NullableLong(reader, 16)),
            StaleReason = reader.IsDBNull(17) ? null : ReadStale(reader.GetString(17)),
            Version = reader.GetInt32(18),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(19),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(20),
            ConfirmedAt = reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            Given = reader.GetInt32(22),
            Cited = reader.GetInt32(23),
            LastGivenAt = reader.IsDBNull(24) ? null : reader.GetFieldValue<DateTimeOffset>(24),
        };
    }

    private static FactSource Source(string kind, long? taskId, string? step, string? author) =>
        new(DbValues.FactSourceKind.FromDb(kind), taskId, step is null ? null : DbValues.StepKind.FromDb(step), author);

    private static async Task<IReadOnlyList<long>> ReadIdsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public static string WriteEvidence(IEnumerable<Evidence> evidence) =>
        new JsonArray([.. evidence.Select(e => (JsonNode)new JsonObject
        {
            ["kind"] = DbValues.EvidenceKind.ToDb(e.Kind),
            ["ref"] = e.Ref,
            ["quote"] = e.Quote,
        })]).ToJsonString();

    public static IReadOnlyList<Evidence> ReadEvidence(string json) =>
        [.. JsonNode.Parse(json)!.AsArray().Select(e => new Evidence(
            DbValues.EvidenceKind.FromDb(e!["kind"]!.GetValue<string>()), e["ref"]!.GetValue<string>(), e["quote"]?.GetValue<string>()))];

    private static string WriteStale(StaleReason reason) =>
        new JsonObject
        {
            ["code"] = reason.Code,
            ["path"] = reason.Path,
            ["count"] = reason.Count,
            ["task_id"] = reason.TaskId,
            ["note"] = reason.Note,
            ["fact_id"] = reason.FactId,
            ["days"] = reason.Days,
        }.ToJsonString();

    private static StaleReason ReadStale(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long? Long(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
        return new StaleReason(Str("code") ?? "unknown", Str("path"), (int?)Long("count"), Long("task_id"), Str("note"), Long("fact_id"), (int?)Long("days"));
    }

    private static long? NullableLong(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static NpgsqlParameter Text(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Jsonb(string name, string value) => new(name, NpgsqlDbType.Jsonb) { Value = value };
}
