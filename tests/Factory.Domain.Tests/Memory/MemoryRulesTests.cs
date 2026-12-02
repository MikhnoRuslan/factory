using Factory.Domain.Memory;

namespace Factory.Domain.Tests.Memory;

/// <summary>The rules of applying a candidate (ADR-0018), the text rules and the memory.md format.</summary>
public sealed class MemoryRulesTests
{
    private static readonly MemoryFact Build = Fact(1, "A clean build needs `dotnet restore --locked-mode`.", []);
    private static readonly MemoryFact Api = Fact(2, "List endpoints return an empty array, never 404.", ["src/Api/**"]);

    [Fact]
    public void A_candidate_without_verified_evidence_is_dropped_whatever_the_curator_said()
    {
        var outcome = MemoryRules.Decide(0, new CuratorDecision(CuratorVerdict.New), "x", [], [Build]);

        Assert.Equal(new ApplyOutcome.Drop(MemoryRules.NoEvidence), outcome);
    }

    [Fact]
    public void A_new_fact_applies_at_once()
    {
        Assert.IsType<ApplyOutcome.Apply>(MemoryRules.Decide(1, new CuratorDecision(CuratorVerdict.New), "Tests use xUnit v3.", [], [Build, Api]));
    }

    [Fact]
    public void A_contradiction_of_an_active_fact_waits_for_a_human_even_when_the_text_is_a_duplicate()
    {
        var decision = new CuratorDecision(CuratorVerdict.Contradicts, FactId: 2, Note: " 404 for a missing parent ");

        var outcome = MemoryRules.Decide(1, decision, Api.Text, Api.Scope, [Build, Api]);

        Assert.Equal(new ApplyOutcome.Conflict(2, "404 for a missing parent"), outcome);
    }

    [Fact]
    public void A_contradiction_of_a_fact_that_is_not_active_is_a_new_fact()
    {
        var retired = Api with { Status = FactStatus.Retired };

        Assert.IsType<ApplyOutcome.Apply>(MemoryRules.Decide(1, new CuratorDecision(CuratorVerdict.Contradicts, FactId: 2, Note: "n"), "other", [], [retired]));
    }

    [Fact]
    public void A_duplicate_merges_only_when_it_is_about_the_same_paths()
    {
        var duplicate = new CuratorDecision(CuratorVerdict.DuplicateOf, FactId: 2);

        Assert.Equal(new ApplyOutcome.Merge(2), MemoryRules.Decide(1, duplicate, "Lists give [] not 404.", ["src/Api/**"], [Api]));
        Assert.IsType<ApplyOutcome.Apply>(MemoryRules.Decide(1, duplicate, "Lists give [] not 404.", ["src/Admin/**"], [Api]));
    }

    [Fact]
    public void The_same_text_merges_even_when_the_curator_called_it_new()
    {
        var outcome = MemoryRules.Decide(1, new CuratorDecision(CuratorVerdict.New), "a clean build needs dotnet restore --locked-mode", [], [Build]);

        Assert.Equal(new ApplyOutcome.Merge(1), outcome);
    }

    [Fact]
    public void What_the_curator_drops_is_dropped()
    {
        Assert.Equal(new ApplyOutcome.Drop(MemoryRules.CuratorDropped), MemoryRules.Decide(2, new CuratorDecision(CuratorVerdict.Drop), "x", [], []));
    }

    [Theory]
    [InlineData(MemoryReviewAction.Accept, FactStatus.Conflict, true)]
    [InlineData(MemoryReviewAction.Accept, FactStatus.Active, false)]
    [InlineData(MemoryReviewAction.Confirm, FactStatus.Stale, true)]
    [InlineData(MemoryReviewAction.Confirm, FactStatus.Active, false)]
    [InlineData(MemoryReviewAction.Retire, FactStatus.Stale, true)]
    [InlineData(MemoryReviewAction.Retire, FactStatus.Conflict, false)]
    [InlineData(MemoryReviewAction.Restore, FactStatus.Retired, true)]
    [InlineData(MemoryReviewAction.Restore, FactStatus.Active, false)]
    public void Human_actions_apply_to_their_statuses(MemoryReviewAction action, FactStatus status, bool allowed) =>
        Assert.Equal(allowed, MemoryRules.Allows(action, status));

    [Fact]
    public void Validation_gives_the_codes_the_ui_renders()
    {
        var errors = FactRules.Validate(new FactInput(FactType.Command, " ", new string('x', 601), []));

        Assert.Equal([("text", "fact_text_too_long"), ("area", "fact_area_required")], errors.Select(e => (e.Path, e.Code)));
    }

    [Fact]
    public void Evidence_merges_without_repeating_a_reference()
    {
        var merged = FactRules.Merge([new Evidence(EvidenceKind.Doc, "README.md")], [new Evidence(EvidenceKind.Doc, "README.md", "q"), new Evidence(EvidenceKind.Log, "build")]);

        Assert.Equal(["README.md", "build"], merged.Select(e => e.Ref));
    }

    [Theory]
    [InlineData("M-12", 12L)]
    [InlineData("M-0", null)]
    [InlineData("12", null)]
    [InlineData("M-1x", null)]
    public void Fact_ids_read_back(string text, long? id) => Assert.Equal(id, FactIds.Parse(text));

    [Fact]
    public void Memory_md_reads_back_what_the_export_wrote()
    {
        var command = Fact(7, "Integration tests need `podman` running.", ["tests/**", "docker/*.yml"]) with
        {
            Type = FactType.Command,
            Area = "Tests",
            Evidence = [new Evidence(EvidenceKind.Code, "tests/Fixture.cs:12"), new Evidence(EvidenceKind.Human, "added by hand")],
        };

        var markdown = MemoryMarkdown.Write("orders-api", [Build, command]);
        var read = MemoryMarkdown.Read(markdown);

        Assert.Contains("<!-- M-7 -->", markdown, StringComparison.Ordinal);
        Assert.Equal(2, read.Count);
        var tests = read.Single(f => f.Area == "Tests");
        Assert.Equal((FactType.Command, command.Text), (tests.Type, tests.Text));
        Assert.Equal(["tests/**", "docker/*.yml"], tests.Scope);
        Assert.Equal([new Evidence(EvidenceKind.Code, "tests/Fixture.cs:12")], tests.Evidence);
        Assert.Equal(Build.Text, read.Single(f => f.Area == "Build").Text);
    }

    [Fact]
    public void Memory_md_skips_what_is_not_a_fact_item()
    {
        const string markdown = "# Notes\n- **convention** before any area\n\n## Build\n\nSome prose.\n- **unknown** type\n- **pitfall** Real one.\n";

        var read = MemoryMarkdown.Read(markdown);

        Assert.Equal(("Build", FactType.Pitfall, "Real one."), (Assert.Single(read).Area, read[0].Type, read[0].Text));
    }

    private static MemoryFact Fact(long id, string text, IReadOnlyList<string> scope) => new()
    {
        Id = id,
        ProjectId = 1,
        Type = FactType.Convention,
        Area = "Build",
        Text = text,
        Scope = scope,
        Evidence = [new Evidence(EvidenceKind.Doc, "README.md", "x")],
        Source = new FactSource(FactSourceKind.Manual),
        Status = FactStatus.Active,
        Version = 1,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };
}
