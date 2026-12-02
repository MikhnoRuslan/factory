using Factory.Domain.Memory;

namespace Factory.Domain.Tests.Memory;

/// <summary>Lint by code and the model's pairs as flags (ADR-0018, T-032).</summary>
public sealed class MemoryLintRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] Files = ["README.md", "src/Api/List.cs", "src/Api/Get.cs", "src/Api/Put.cs", "src/Api/Del.cs", "src/Web/App.tsx"];

    [Fact]
    public void A_fact_whose_evidence_or_scope_path_is_gone_is_flagged()
    {
        var code = Fact(["src/Api/**"]) with { Evidence = [new Evidence(EvidenceKind.Code, "src/Api/Old.cs:12-14", "x")] };
        var scope = Fact(["src/Billing/**"]);
        var link = Fact([]) with { Evidence = [new Evidence(EvidenceKind.Doc, "https://wiki.example/build", "x"), new Evidence(EvidenceKind.Ticket, "SHOP-1", "x")] };

        Assert.Equal(new StaleReason("path_deleted", Path: "src/Api/Old.cs"), MemoryLintRules.Check(code, Files, [], Now));
        Assert.Equal(new StaleReason("path_deleted", Path: "src/Billing/**"), MemoryLintRules.Check(scope, Files, [], Now));
        Assert.Null(MemoryLintRules.Check(link, Files, [], Now));
    }

    [Fact]
    public void A_fact_whose_scope_changed_mostly_since_confirmation_is_flagged()
    {
        var fact = Fact(["src/Api/**"]);

        Assert.Equal(new StaleReason("files_changed", Count: 3), MemoryLintRules.Check(fact, Files, ["src/Api/List.cs", "src/Api/Get.cs", "src/Api/Put.cs"], Now));
        Assert.Null(MemoryLintRules.Check(fact, Files, ["src/Api/List.cs", "src/Api/Get.cs", "src/Web/App.tsx"], Now));
        Assert.Null(MemoryLintRules.Check(fact, Files, null, Now));

        // Half of the scope's files were deleted: what is left of the folder is not what the fact was about.
        Assert.Equal(new StaleReason("files_changed", Count: 4),
            MemoryLintRules.Check(fact, Files, ["src/Api/A.cs", "src/Api/B.cs", "src/Api/C.cs", "src/Api/D.cs"], Now));
    }

    [Fact]
    public void A_fact_nobody_used_or_confirmed_for_half_a_year_is_flagged()
    {
        var old = Fact([]) with { CreatedAt = Now.AddDays(-200) };

        Assert.Equal(new StaleReason("unused", Days: 200), MemoryLintRules.Check(old, Files, [], Now));
        Assert.Null(MemoryLintRules.Check(old with { LastGivenAt = Now.AddDays(-10) }, Files, [], Now));
        Assert.Null(MemoryLintRules.Check(old with { ConfirmedAt = Now.AddDays(-10) }, Files, [], Now));
    }

    [Fact]
    public void A_contradiction_flags_both_facts_and_a_duplicate_only_the_newer()
    {
        var flags = MemoryLintRules.Flags(
        [
            new LintPair(LintPairKind.Contradiction, 1, 2, "other command"),
            new LintPair(LintPairKind.Duplicate, 7, 5, "same"),
            new LintPair(LintPairKind.Duplicate, 8, 99, "not active"),
            new LintPair(LintPairKind.Contradiction, 3, 3, "itself"),
        ], new HashSet<long> { 1, 2, 3, 5, 7, 8 });

        Assert.Equal(
        [
            new LintFlag(1, new StaleReason("conflicts_with", FactId: 2, Note: "other command")),
            new LintFlag(2, new StaleReason("conflicts_with", FactId: 1, Note: "other command")),
            new LintFlag(7, new StaleReason("duplicate_of", FactId: 5, Note: "same")),
        ], flags);
    }

    private static MemoryFact Fact(IReadOnlyList<string> scope) => new()
    {
        Id = 1,
        ProjectId = 1,
        Type = FactType.Convention,
        Area = "Api",
        Text = "t",
        Scope = scope,
        Evidence = [new Evidence(EvidenceKind.Doc, "README.md", "x")],
        Source = new FactSource(FactSourceKind.Manual),
        Status = FactStatus.Active,
        Version = 1,
        CreatedAt = Now.AddDays(-1),
        UpdatedAt = Now.AddDays(-1),
    };
}
