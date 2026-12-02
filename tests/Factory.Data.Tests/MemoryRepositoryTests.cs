using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Factory.Testing;
using Npgsql;

namespace Factory.Data.Tests;

/// <summary>
/// Project memory on a real database (T-031, ADR-0018): the rules of applying candidates, the conflict lifecycle with
/// never two active versions, what steps report, the log, and the queue of the curator.
/// </summary>
public sealed class MemoryRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private MemoryRepository _memory = null!;
    private long _project;
    private long _task;

    private static readonly Evidence Doc = new(EvidenceKind.Doc, "README.md", "dotnet restore --locked-mode");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _memory = new MemoryRepository(DataSource);
        _project = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
        _task = await NewTaskAsync("first");
    }

    [Fact]
    public async Task A_grounded_candidate_becomes_active_and_a_guess_is_dropped_with_a_log_line()
    {
        await AddAsync(Candidate("A clean build needs `dotnet restore --locked-mode`.", Doc), Candidate("The build is probably faster without analyzers."));

        var outcomes = await CurateAllAsync();

        Assert.Equal([typeof(ApplyOutcome.Apply), typeof(ApplyOutcome.Drop)], outcomes.Values.Select(o => o.GetType()));
        var fact = Assert.Single(await _memory.ListAsync(_project, Ct));
        Assert.Equal((FactStatus.Active, FactSourceKind.Agent, _task, StepKind.Implement), (fact.Status, fact.Source.Kind, fact.Source.TaskId, fact.Source.Step));
        var events = await _memory.ListEventsAsync(_project, cancellationToken: Ct);
        Assert.Equal([MemoryEventKind.Dropped, MemoryEventKind.Learned], events.Select(e => e.Kind));
        Assert.Equal("The build is probably faster without analyzers.", events[0].Note);
        var task = await _memory.TaskMemoryAsync(_task, Ct);
        Assert.Equal([fact.Id], task.Learned.Select(f => f.Id));
        Assert.Equal(["The build is probably faster without analyzers."], task.Dropped);
        Assert.Empty(await _memory.TasksToCurateAsync(10, Ct));
    }

    [Fact]
    public async Task A_duplicate_merges_its_evidence_into_the_active_fact()
    {
        var fact = await ManualAsync("A clean build needs `dotnet restore --locked-mode`.");
        await AddAsync(Candidate("a clean build needs dotnet restore --locked-mode", new Evidence(EvidenceKind.Log, "build", "NU1004")));

        await CurateAllAsync(new CuratorDecision(CuratorVerdict.DuplicateOf, FactId: fact.Id));

        var merged = Assert.Single(await _memory.ListAsync(_project, Ct));
        Assert.Equal(["added by hand", "build"], merged.Evidence.Select(e => e.Ref));
        Assert.Equal(MemoryEventKind.Merged, (await _memory.ListEventsAsync(_project, cancellationToken: Ct))[0].Kind);
    }

    [Fact]
    public async Task Accepting_a_conflict_retires_the_old_fact_and_moves_other_conflicts_to_the_new_one()
    {
        var old = await ManualAsync("Lists return 404 when nothing matches.");
        var first = await ConflictAsync(old.Id, "Lists return an empty array when nothing matches.");
        var second = await ConflictAsync(old.Id, "Lists return 204 when nothing matches.");

        await _memory.ReviewAsync(first, MemoryReviewAction.Accept, "local", Ct);

        var facts = (await _memory.ListAsync(_project, Ct)).ToDictionary(f => f.Id);
        Assert.Equal(FactStatus.Retired, facts[old.Id].Status);
        Assert.Equal((FactStatus.Active, (long?)old.Id), (facts[first].Status, facts[first].Supersedes));
        Assert.Equal(new FactConflict(first, "differs", ConflictChange.TargetReplaced, old.Id), facts[second].Conflict);
        Assert.Single(facts.Values, f => f.Status == FactStatus.Active);
    }

    [Fact]
    public async Task Retiring_the_contradicted_fact_applies_the_waiting_one()
    {
        var old = await ManualAsync("Tests run with `dotnet test`.");
        var waiting = await ConflictAsync(old.Id, "Tests run with `./build.ps1 test`.");

        await _memory.ReviewAsync(old.Id, MemoryReviewAction.Retire, "local", Ct);

        var fact = await _memory.GetAsync(waiting, Ct);
        Assert.Equal((FactStatus.Active, null), (fact!.Status, fact.Conflict));
    }

    [Fact]
    public async Task Retiring_a_fact_with_several_waiting_conflicts_applies_the_oldest_and_the_rest_wait_on_it()
    {
        var old = await ManualAsync("Tests run with `dotnet test`.");
        var first = await ConflictAsync(old.Id, "Tests run with `./build.ps1 test`.");
        var second = await ConflictAsync(old.Id, "Tests run with `make test`.");

        await _memory.ReviewAsync(old.Id, MemoryReviewAction.Retire, "local", Ct);

        var facts = (await _memory.ListAsync(_project, Ct)).ToDictionary(f => f.Id);
        Assert.Equal(FactStatus.Active, facts[first].Status);
        Assert.Equal((FactStatus.Conflict, first, ConflictChange.TargetReplaced), (facts[second].Status, facts[second].Conflict!.FactId, facts[second].Conflict!.Change));
    }

    [Fact]
    public async Task Restoring_a_fact_replaced_twice_makes_the_last_replacement_a_conflict_and_moves_its_conflicts()
    {
        var old = await ManualAsync("Lists return 404 when nothing matches.");
        var middle = await ConflictAsync(old.Id, "Lists return an empty array when nothing matches.");
        await _memory.ReviewAsync(middle, MemoryReviewAction.Accept, "local", Ct);
        var last = await ConflictAsync(middle, "Lists return an empty page when nothing matches.");
        await _memory.ReviewAsync(last, MemoryReviewAction.Accept, "local", Ct);
        var waiting = await ConflictAsync(last, "Lists return 204 when nothing matches.");

        await _memory.ReviewAsync(old.Id, MemoryReviewAction.Restore, "local", Ct);

        var facts = (await _memory.ListAsync(_project, Ct)).ToDictionary(f => f.Id);
        Assert.Equal([old.Id], facts.Values.Where(f => f.Status == FactStatus.Active).Select(f => f.Id));
        Assert.Equal(FactStatus.Retired, facts[middle].Status);
        Assert.Equal((FactStatus.Conflict, old.Id), (facts[last].Status, facts[last].Conflict!.FactId));
        Assert.Equal((old.Id, ConflictChange.TargetRestored), (facts[waiting].Conflict!.FactId, facts[waiting].Conflict!.Change));
    }

    [Fact]
    public async Task A_rewrite_of_the_curator_past_the_limits_is_dropped_and_only_guesses_count_as_dropped()
    {
        await AddAsync(Candidate("Builds need the SDK.", Doc));

        var outcome = Assert.Single((await CurateAllAsync(new CuratorDecision(CuratorVerdict.New,
            Scope: [.. Enumerable.Range(0, FactRules.MaxScope + 1).Select(i => $"src/{i}/**")]))).Values);

        Assert.Equal(new ApplyOutcome.Drop(MemoryRules.CuratorDropped), outcome);
        Assert.Empty(await _memory.ListAsync(_project, Ct));
        Assert.Empty((await _memory.TaskMemoryAsync(_task, Ct)).Dropped);
    }

    [Fact]
    public async Task Restoring_a_replaced_fact_makes_its_replacement_a_conflict_again()
    {
        var old = await ManualAsync("Lists return 404 when nothing matches.");
        var replacement = await ConflictAsync(old.Id, "Lists return an empty array when nothing matches.");
        await _memory.ReviewAsync(replacement, MemoryReviewAction.Accept, "local", Ct);

        await _memory.ReviewAsync(old.Id, MemoryReviewAction.Restore, "local", Ct);

        var facts = (await _memory.ListAsync(_project, Ct)).ToDictionary(f => f.Id);
        Assert.Equal(FactStatus.Active, facts[old.Id].Status);
        Assert.Equal((FactStatus.Conflict, null), (facts[replacement].Status, facts[replacement].Supersedes));
        Assert.Equal((old.Id, ConflictChange.TargetRestored), (facts[replacement].Conflict!.FactId, facts[replacement].Conflict!.Change));
    }

    [Fact]
    public async Task Keeping_both_applies_the_conflict_next_to_the_old_fact_and_keeping_the_old_retires_it()
    {
        var old = await ManualAsync("Use `Result<T>` for errors.");
        var both = await ConflictAsync(old.Id, "Use exceptions for errors in the importer.");
        var dropped = await ConflictAsync(old.Id, "Use exceptions for errors.");

        await _memory.ReviewAsync(both, MemoryReviewAction.KeepBoth, "local", Ct);
        await _memory.ReviewAsync(dropped, MemoryReviewAction.KeepExisting, "local", Ct);

        var facts = (await _memory.ListAsync(_project, Ct)).ToDictionary(f => f.Id);
        Assert.Equal((FactStatus.Active, FactStatus.Active, FactStatus.Retired), (facts[old.Id].Status, facts[both].Status, facts[dropped].Status));
        var resolved = (await _memory.ListEventsAsync(_project, cancellationToken: Ct)).Where(e => e.Kind == MemoryEventKind.Resolved).Select(e => e.Resolution);
        Assert.Equal([MemoryReviewAction.KeepExisting, MemoryReviewAction.KeepBoth], resolved);
    }

    [Fact]
    public async Task Editing_a_fact_keeps_its_old_version_and_asks_its_conflicts_to_compare_again()
    {
        var fact = await ManualAsync("Tests run with `dotnet test`.");
        var waiting = await ConflictAsync(fact.Id, "Tests run with `./build.ps1 test`.");

        var edited = await _memory.UpdateAsync(fact.Id, new FactInput(FactType.Command, "Tests", "Tests run with `dotnet test --no-build`.", ["tests/**"], []), "local", Ct);

        Assert.Equal(2, edited.Version);
        Assert.Equal(["tests/**"], edited.Scope);
        Assert.Equal(["edited by hand"], edited.Evidence.Select(e => e.Ref));
        Assert.Equal(ConflictChange.TargetEdited, (await _memory.GetAsync(waiting, Ct))!.Conflict!.Change);
        await using var versions = DataSource.CreateCommand($"SELECT text FROM memory_fact_versions WHERE fact_id = {fact.Id} ORDER BY version");
        await using var reader = await versions.ExecuteReaderAsync(Ct);
        var texts = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            texts.Add(reader.GetString(0));
        }

        Assert.Equal(["Tests run with `dotnet test`.", "Tests run with `dotnet test --no-build`."], texts);
    }

    [Fact]
    public async Task Actions_on_the_wrong_status_and_unknown_facts_are_refused()
    {
        var fact = await ManualAsync("Tests run with `dotnet test`.");

        Assert.Equal("fact_invalid_state", (await Assert.ThrowsAsync<MemoryException>(() => _memory.ReviewAsync(fact.Id, MemoryReviewAction.Accept, "local", Ct))).Code);
        Assert.Equal("fact_unknown", (await Assert.ThrowsAsync<MemoryException>(() => _memory.ReviewAsync(999, MemoryReviewAction.Retire, "local", Ct))).Code);
        Assert.Equal("fact_invalid", (await Assert.ThrowsAsync<MemoryException>(
            () => _memory.AddAsync(_project, new FactInput(FactType.Command, "Build", " ", []), "local", Ct))).Code);
    }

    [Fact]
    public async Task A_contradiction_from_an_agent_flags_the_active_fact_at_once()
    {
        var fact = await ManualAsync("Tests run with `dotnet test`.");

        Assert.True(await _memory.FlagContradictionAsync(_task, fact.Id, "The repo uses `./build.ps1 test`.", Ct));
        Assert.False(await _memory.FlagContradictionAsync(_task, fact.Id, "again", Ct));

        var flagged = (await _memory.GetAsync(fact.Id, Ct))!;
        Assert.Equal(FactStatus.Stale, flagged.Status);
        Assert.Equal(StaleReason.Contradiction(_task, "The repo uses `./build.ps1 test`."), flagged.StaleReason);

        await _memory.ReviewAsync(fact.Id, MemoryReviewAction.Confirm, "local", Ct);
        Assert.Equal((FactStatus.Active, null), ((await _memory.GetAsync(fact.Id, Ct))!.Status, (await _memory.GetAsync(fact.Id, Ct))!.StaleReason));
    }

    [Fact]
    public async Task A_step_run_is_given_a_fact_once_and_a_rerun_gets_the_version_it_was_given()
    {
        var fact = await ManualAsync("Tests run with `dotnet test`.");
        var step = await StepRunAsync(_task);
        Assert.Null(await _memory.SnapshotAsync(step, Ct));

        await _memory.GiveAsync(_task, step, [fact], Ct);
        await _memory.GiveAsync(_task, step, [fact], Ct);
        await _memory.UpdateAsync(fact.Id, new FactInput(FactType.Convention, "Build", "Tests run with `./build.ps1 test`.", []), "local", Ct);

        var given = Assert.Single((await _memory.SnapshotAsync(step, Ct))!);
        Assert.Equal(("Tests run with `dotnet test`.", 1), (given.Text, given.Version));
        var stored = (await _memory.GetAsync(fact.Id, Ct))!;
        Assert.Equal((1, 2), (stored.Given, stored.Version));
        Assert.NotNull(stored.LastGivenAt);
        Assert.Equal([fact.Id], (await _memory.TaskMemoryAsync(_task, Ct)).Given.Select(f => f.Id));
    }

    [Fact]
    public async Task A_lint_pass_flags_active_facts_and_logs_what_it_checked()
    {
        var gone = await ManualAsync("Billing lives in `src/Billing`.");
        var retired = await ManualAsync("Old fact.");
        await _memory.ReviewAsync(retired.Id, MemoryReviewAction.Retire, "local", Ct);

        var edited = await ManualAsync("Docs live in `docs/`.");
        await _memory.UpdateAsync(edited.Id, new FactInput(FactType.Convention, "Build", "Docs live in `doc/`.", []), "local", Ct);

        var flagged = await _memory.LintedAsync(_project, 3,
        [
            new LintFlag(gone.Id, new StaleReason("path_deleted", Path: "src/Billing"), gone.Version),
            new LintFlag(retired.Id, new StaleReason("unused", Days: 200)),
            new LintFlag(edited.Id, new StaleReason("path_deleted", Path: "docs"), edited.Version),
        ], Ct);

        Assert.Equal(1, flagged);
        Assert.Equal(FactStatus.Active, (await _memory.GetAsync(edited.Id, Ct))!.Status);
        var fact = (await _memory.GetAsync(gone.Id, Ct))!;
        Assert.Equal((FactStatus.Stale, "path_deleted", "src/Billing"), (fact.Status, fact.StaleReason!.Code, fact.StaleReason.Path));
        var events = await _memory.ListEventsAsync(_project, cancellationToken: Ct);
        Assert.Equal((MemoryEventKind.Lint, MemoryActor.Lint, 3, 1), (events[0].Kind, events[0].Actor, events[0].Checked!.Value, events[0].Flagged!.Value));
        Assert.Equal((MemoryEventKind.Flagged, gone.Id), (events[1].Kind, events[1].FactId!.Value));
        Assert.NotNull(await _memory.LastLintAsync(_project, Ct));
    }

    [Fact]
    public async Task A_step_counts_once_per_fact_it_cited_and_only_facts_of_its_project()
    {
        var fact = await ManualAsync("Tests run with `dotnet test`.");
        var otherProject = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("billing"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
        var foreign = await _memory.AddAsync(otherProject, new FactInput(FactType.Command, "Build", "Other project fact.", []), "local", Ct);
        var step = await StepRunAsync(_task);

        await _memory.RecordCitedAsync(_task, step, [fact.Id, foreign.Id], Ct);
        await _memory.RecordCitedAsync(_task, step, [fact.Id], Ct);

        Assert.Equal((1, 0), ((await _memory.GetAsync(fact.Id, Ct))!.Cited, (await _memory.GetAsync(foreign.Id, Ct))!.Cited));
        Assert.Equal([fact.Id], (await _memory.TaskMemoryAsync(_task, Ct)).Cited);
    }

    [Fact]
    public async Task A_retried_step_replaces_its_pending_candidates()
    {
        var step = await StepRunAsync(_task);
        await _memory.AddCandidatesAsync(_task, step, [Candidate("first try", Doc) with { StepRunId = step }], Ct);

        await _memory.AddCandidatesAsync(_task, step, [Candidate("second try", Doc) with { StepRunId = step }], Ct);

        Assert.Equal(["second try"], (await _memory.CandidatesAsync(_task, pendingOnly: true, Ct)).Select(c => c.Text));
    }

    [Fact]
    public async Task Only_ended_tasks_are_harvested_and_curated_and_harvest_happens_once()
    {
        await AddAsync(Candidate("pending", Doc));
        Assert.Empty(await _memory.TasksToCurateAsync(10, Ct));
        Assert.Empty(await _memory.TasksToHarvestAsync(10, Ct));

        await EndAsync(_task);

        Assert.Equal([_task], await _memory.TasksToHarvestAsync(10, Ct));
        Assert.True(await _memory.HarvestAsync(_task, [Candidate("answer", new Evidence(EvidenceKind.Human, "answer"))], Ct));
        Assert.False(await _memory.HarvestAsync(_task, [Candidate("answer", new Evidence(EvidenceKind.Human, "answer"))], Ct));
        Assert.Empty(await _memory.TasksToHarvestAsync(10, Ct));
        Assert.Equal([_task], await _memory.TasksToCurateAsync(10, Ct));
        Assert.Equal(2, (await _memory.CandidatesAsync(_task, pendingOnly: true, Ct)).Count);
    }

    [Fact]
    public async Task The_log_cannot_be_changed()
    {
        await ManualAsync("Tests run with `dotnet test`.");

        await using var update = DataSource.CreateCommand("UPDATE memory_events SET note = 'x'");
        var error = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync(Ct));

        Assert.Contains("append-only", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_and_export_go_through_memory_md()
    {
        var count = await _memory.ImportAsync(_project, MemoryMarkdown.Read("## Build\n\n- **command** Run `make all`.\n- **pitfall** \n"), Ct);
        var markdown = await _memory.ExportAsync(_project, "orders-api", "local", Ct);

        Assert.Equal(1, count);
        var fact = Assert.Single(await _memory.ListAsync(_project, Ct));
        Assert.Equal((FactSourceKind.Repo, FactStatus.Active, ".factory/memory.md"), (fact.Source.Kind, fact.Status, fact.Evidence[0].Ref));
        Assert.Contains("- **command** Run `make all`.", markdown, StringComparison.Ordinal);
        Assert.Equal([MemoryEventKind.Exported, MemoryEventKind.Imported], (await _memory.ListEventsAsync(_project, cancellationToken: Ct)).Select(e => e.Kind));
    }

    private static NewCandidate Candidate(string text, params Evidence[] evidence) =>
        new(new FactSource(FactSourceKind.Agent, null, StepKind.Implement), FactType.Command, "Build", text, [], evidence);

    private Task AddAsync(params NewCandidate[] candidates) => _memory.AddCandidatesAsync(_task, null, candidates, Ct);

    /// <summary>Files every pending candidate of the task with the given decision, or "new" for each.</summary>
    private async Task<IReadOnlyDictionary<long, ApplyOutcome>> CurateAllAsync(CuratorDecision? decision = null)
    {
        var pending = await _memory.CandidatesAsync(_task, pendingOnly: true, Ct);
        return await _memory.ApplyAsync(_project, [.. pending.Select(c => (c, (CuratorDecision?)(decision ?? new CuratorDecision(CuratorVerdict.New))))], Ct);
    }

    private Task<MemoryFact> ManualAsync(string text) =>
        _memory.AddAsync(_project, new FactInput(FactType.Convention, "Build", text, []), "local", Ct);

    /// <summary>A candidate from a new task that the curator says contradicts <paramref name="target"/>.</summary>
    private async Task<long> ConflictAsync(long target, string text)
    {
        var task = await NewTaskAsync(text);
        await _memory.AddCandidatesAsync(task, null, [Candidate(text, Doc)], Ct);
        var candidate = Assert.Single(await _memory.CandidatesAsync(task, pendingOnly: true, Ct));
        var outcome = (await _memory.ApplyAsync(_project, [(candidate, new CuratorDecision(CuratorVerdict.Contradicts, FactId: target, Note: "differs"))], Ct))[candidate.Id];
        Assert.IsType<ApplyOutcome.Conflict>(outcome);
        return (await _memory.CandidatesAsync(task, pendingOnly: false, Ct)).Single().FactId!.Value;
    }

    private async Task<long> NewTaskAsync(string title) =>
        (await new TaskRepository(DataSource).AddAsync(new NewTask(_project, TaskSource.Manual, null, title, "description"), Ct)).Task.Id;

    private async Task EndAsync(long task)
    {
        await using var command = DataSource.CreateCommand($"UPDATE tasks SET status = 'done', outcome = 'branch_ready', finished_at = now() WHERE id = {task}");
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<long> StepRunAsync(long task)
    {
        await using var command = DataSource.CreateCommand(
            $"INSERT INTO step_runs (task_id, kind, name, executor, status) VALUES ({task}, 'implement', 'Implement', 'claude', 'succeeded') RETURNING id");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
