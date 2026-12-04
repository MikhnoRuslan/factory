using Factory.Domain;
using Factory.Domain.Risk;
using Factory.Scm.Publishing;

namespace Factory.Scm.Tests.Publishing;

/// <summary>The pull request text: the agent's title, changes and notes, plus what the factory adds itself.</summary>
public sealed class PullRequestTextTests : IDisposable
{
    private const string Notes = """
        {"title":"ABC-12: Add order export","changes":{"new":["CSV export of orders from the orders page","Tests for the export"],
         "update":["Orders page shows the export button"],"fix":[],"remove":[],"refactor":[]},
         "notes":["The export endpoint is new: `GET /api/orders/export`"],"learnings":[],"memory_cited":[]}
        """;

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "factory-prtext-" + Guid.NewGuid().ToString("N")[..8]);

    public PullRequestTextTests() => Directory.CreateDirectory(_repo);

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    [Fact]
    public void Description_has_the_changes_notes_issue_acceptance_checklist_and_source_in_this_order()
    {
        Write(".github/PULL_REQUEST_TEMPLATE.md", "## Description\n\nWhat and why.\n\n## Checklist\n\n- [x] Tests added\n- [ ] Docs updated\n\n## Screenshots\n");

        var text = PullRequestTextBuilder.Build(Task(), Notes, "### Acceptance passed (run 1)\n\n| Gate | Status |", _repo, "http://localhost:5180/tasks/7");

        Assert.Equal("ABC-12: Add order export", text.Title);
        var body = text.Body.ReplaceLineEndings("\n");
        Assert.Contains("## Changes\n\nNew:\n- CSV export of orders from the orders page\n- Tests for the export\n\nUpdate:\n- Orders page shows the export button\n", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix:", body, StringComparison.Ordinal);
        Assert.Contains("Notes:\n- The export endpoint is new: `GET /api/orders/export`", body, StringComparison.Ordinal);
        Assert.Contains("## Issue\n\nABC-12", body, StringComparison.Ordinal);
        Assert.Contains("## Acceptance\n\n**Acceptance** passed (run 1)", body, StringComparison.Ordinal);
        Assert.Contains("## Checklist\n\n- [ ] Tests added\n- [ ] Docs updated", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Screenshots", body, StringComparison.Ordinal);
        Assert.EndsWith("<sub>Opened by Dark Factory: [task 7](http://localhost:5180/tasks/7).</sub>\n", body, StringComparison.Ordinal);
        Assert.True(Index(body, "## Changes") < Index(body, "## Issue") && Index(body, "## Issue") < Index(body, "## Acceptance")
            && Index(body, "## Acceptance") < Index(body, "## Checklist"));
    }

    [Fact]
    public void Merge_commit_carries_the_title_the_changes_and_the_notes()
    {
        var text = PullRequestTextBuilder.Build(Task(), Notes, null, _repo, null);

        Assert.Equal("ABC-12: Add order export", text.Commit.Title);
        Assert.StartsWith("New:\n- CSV export", text.Commit.Message.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.EndsWith("Notes:\n- The export endpoint is new: `GET /api/orders/export`", text.Commit.Message.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_release_notes_or_a_template_the_task_title_and_the_factorys_sections_remain()
    {
        var text = PullRequestTextBuilder.Build(Task() with { Source = TaskSource.Manual, ExternalRef = null }, null, null, _repo, null);

        Assert.Equal("Add order export", text.Title);
        Assert.Equal("<sub>Opened by Dark Factory, task 7.</sub>\n", text.Body);
    }

    [Fact]
    public void Agents_line_breaks_do_not_break_the_list()
    {
        const string notes = """{"title":"Fix\nrounding","changes":{"new":[],"update":[],"fix":["Totals round\n  half up"],"remove":[],"refactor":[]},"notes":[" "],"learnings":[],"memory_cited":[]}""";

        var text = PullRequestTextBuilder.Build(Task(), notes, null, _repo, null);

        Assert.Equal("Fix rounding", text.Title);
        Assert.Contains("- Totals round half up\n", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Notes:", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_adds_risk_testing_revert_and_decisions_around_the_acceptance()
    {
        var risk = new RiskAssessment(RiskLevel.High, ChangeSize.Full, 140, 6,
        [
            new RiskReason(RiskReasons.Migration, RiskLevel.High, "db/migrations/V3__orders.sql"),
            new RiskReason(RiskReasons.ProjectRule, RiskLevel.High, "src/Billing/Invoice.cs", "src/Billing/**"),
            new RiskReason(RiskReasons.ManyLines, RiskLevel.Medium),
        ]);
        var at = new DateTimeOffset(2026, 12, 4, 10, 15, 0, TimeSpan.Zero);
        var evidence = new PullRequestEvidence(risk, MergeHeld: true, CriticRounds: 3, Fixes: 1, ChosenRound: 2, PairedReviews: 3,
            ["Export_writes_a_header (`tests/ExportTests.cs`)"],
            [new HumanDecision(at, "alice", "approve_plan"), new HumanDecision(at.AddHours(1), "bob", "take_round", 2)]);
        const string notes = """
            {"title":"ABC-12: Add order export","changes":{"new":["CSV export"],"update":[],"fix":[],"remove":[],"refactor":[]},
             "notes":[],"revert":["Run the down script of V3 to drop the export table."],"learnings":[],"memory_cited":[]}
            """;

        var body = PullRequestTextBuilder.Build(Task(), notes, "### Acceptance passed (run 1)", _repo, null, evidence).Body.ReplaceLineEndings("\n");

        Assert.Contains("## Risk\n\n**High**, size full (140 changed lines in 6 files", body, StringComparison.Ordinal);
        Assert.Contains("A person merges this pull request", body, StringComparison.Ordinal);
        Assert.Contains("- Schema migration or data script (high): `db/migrations/V3__orders.sql`", body, StringComparison.Ordinal);
        Assert.Contains("- Project rule `src/Billing/**` (high): `src/Billing/Invoice.cs`", body, StringComparison.Ordinal);
        Assert.Contains("- Many changed lines (140) (medium)\n", body, StringComparison.Ordinal);
        Assert.Contains("- Critic rounds: 3, 3 reviews by two reviewers on different models (high risk); round 2 taken", body, StringComparison.Ordinal);
        Assert.Contains("- Fixes after acceptance or security review: 1", body, StringComparison.Ordinal);
        Assert.Contains("  - Export_writes_a_header (`tests/ExportTests.cs`)", body, StringComparison.Ordinal);
        Assert.Contains("- Run the down script of V3 to drop the export table.", body, StringComparison.Ordinal);
        Assert.Contains("**Warning:** the change has a schema migration", body, StringComparison.Ordinal);
        Assert.DoesNotContain("give no manual steps", body, StringComparison.Ordinal);
        Assert.Contains("- 2026-12-04 10:15 UTC: alice approved the plan", body, StringComparison.Ordinal);
        Assert.Contains("- 2026-12-04 11:15 UTC: bob took round 2", body, StringComparison.Ordinal);
        Assert.True(Index(body, "## Issue") < Index(body, "## Risk") && Index(body, "## Risk") < Index(body, "## Testing")
            && Index(body, "## Testing") < Index(body, "## Acceptance") && Index(body, "## Acceptance") < Index(body, "## How to revert")
            && Index(body, "## How to revert") < Index(body, "## Decisions"));
    }

    [Fact]
    public void Revert_section_says_when_a_migration_or_deletion_has_no_manual_steps()
    {
        var risk = new RiskAssessment(RiskLevel.High, ChangeSize.Full, 3, 1, [new RiskReason(RiskReasons.DeletedFile, RiskLevel.High, "src/Legacy.cs")]);
        var evidence = new PullRequestEvidence(risk, false, 1, 0, null, 0, [], []);

        var text = PullRequestTextBuilder.RevertSection(evidence, []).ReplaceLineEndings("\n");

        Assert.StartsWith("## How to revert\n\n- Revert the merge commit of this pull request.\n", text, StringComparison.Ordinal);
        Assert.Contains("the change deletes files (`src/Legacy.cs`)", text, StringComparison.Ordinal);
        Assert.Contains("The release notes give no manual steps for this", text, StringComparison.Ordinal);
        Assert.Contains("No person decided anything", PullRequestTextBuilder.DecisionsSection(evidence), StringComparison.Ordinal);
    }

    [Fact]
    public void Low_risk_change_has_no_merge_note_and_says_nothing_raised_it()
    {
        var evidence = new PullRequestEvidence(new RiskAssessment(RiskLevel.Low, ChangeSize.Lite, 30, 2, []), false, 1, 0, null, 0, [], []);

        var text = PullRequestTextBuilder.RiskSection(evidence);

        Assert.Contains("**Low**, size lite", text, StringComparison.Ordinal);
        Assert.Contains("No path or kind of change raised it.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("merges", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Risk_section_names_the_findings_left_to_a_person()
    {
        var risk = new RiskAssessment(RiskLevel.High, ChangeSize.Lite, 30, 2,
            [new RiskReason(RiskReasons.SecurityDecision, RiskLevel.High, "src/Rates/RatesEndpoint.cs", "authorization")]);
        var evidence = new PullRequestEvidence(risk, true, 0, 0, null, 0, [], [],
            [new DecisionFinding("medium", "authorization", "The rates endpoint is open without sign-in.", "src/Rates/RatesEndpoint.cs", 14)]);

        var text = PullRequestTextBuilder.RiskSection(evidence).ReplaceLineEndings("\n");

        Assert.Contains("- Security finding left to a person (authorization) (high): `src/Rates/RatesEndpoint.cs`", text, StringComparison.Ordinal);
        Assert.Contains("- medium, authorization in `src/Rates/RatesEndpoint.cs:14`: The rates endpoint is open without sign-in.", text, StringComparison.Ordinal);
        Assert.Contains("- Critic: did not review this change", PullRequestTextBuilder.TestingSection(evidence, false), StringComparison.Ordinal);
    }

    private static FactoryTask Task() => new()
    {
        Id = 7,
        ProjectId = 1,
        Source = TaskSource.Jira,
        ExternalRef = "ABC-12",
        Title = "Add order export",
        Description = "d",
        Status = FactoryTaskStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static int Index(string text, string part) => text.IndexOf(part, StringComparison.Ordinal);

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
